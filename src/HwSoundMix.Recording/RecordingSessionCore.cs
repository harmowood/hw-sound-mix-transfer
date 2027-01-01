using System.Diagnostics;
using HwSoundMix.Mixing;

namespace HwSoundMix.Recording;

/// <summary>
/// 1回分の録音。全体と音源別のWAVを同じ時間軸で書く。
/// 音声スレッド1本が<see cref="TryEnqueueBlock"/>を呼び、ファイル操作はすべて専用の書込スレッドで行う。
/// </summary>
public sealed class RecordingSessionCore : IDisposable
{
    public static readonly TimeSpan DefaultStopTimeout = TimeSpan.FromSeconds(5);

    private const int TimeoutErrorCode = unchecked((int)0x800705B4);
    private const int MaxFolderAttempts = 10_000;

    private readonly RecordingTrackSpec[] tracks;
    private readonly string parentDirectory;
    private readonly DateTimeOffset startedAt;
    private readonly IRecordingFileSystem fileSystem;
    private readonly Action<RecordingFailureKind>? onStopRequested;
    private readonly long maxBlocks;
    private readonly RecordingRingBuffer ring;
    private readonly Thread writerThread;
    private readonly AutoResetEvent wake = new(false);
    private readonly Lock stopGate = new();

    // スレッド間の合図。0か1。
    private int closed;    // 新規受付を閉じた
    private int enqueuing; // 音声スレッドがコピー中
    private int sleeping;  // 書込スレッドが待機中
    private int draining;  // 受理済みのコピーが終わり、残量を出し切ってよい
    private int stopping;  // Stopが始まった

    private int failure;   // RecordingFailureKind。最初の1つだけを残す
    private int failureCode;
    private Exception? quiesceError;
    private Task? quiesce;

    // 音声スレッドだけが使う。
    private long lastEnqueued = -1;

    // 書込スレッドだけが使い、終了後にほかのスレッドが読む。
    private readonly List<WavTrackWriter> writers = [];
    private readonly RecordingMasterMixer master;
    private readonly float[] masterBlock = new float[MixFormat.BlockFrames];
    private readonly float[] silence = new float[MixFormat.BlockFrames];
    private string[] fileNames = [];
    private long startBlock = -1, endBlock = -1, totalBlocks, skippedBlocks;
    private Exception? closeError;
    private string? sessionDirectory;

    private RecordingSessionCore(RecordingSessionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ParentDirectory);
        if (!Path.IsPathFullyQualified(options.ParentDirectory))
            throw new ArgumentException("The parent folder must be an absolute path.", nameof(options));
        ArgumentNullException.ThrowIfNull(options.Tracks);
        ArgumentNullException.ThrowIfNull(options.FileSystem);
        ArgumentNullException.ThrowIfNull(options.Clock);

        tracks = [.. options.Tracks];
        if (tracks.Length is < 1 or > MixFormat.MaxSources)
            throw new ArgumentOutOfRangeException(nameof(options), $"Tracks must be 1 to {MixFormat.MaxSources}.");
        foreach (RecordingTrackSpec track in tracks)
        {
            if (track?.DisplayName is null)
                throw new ArgumentException("Tracks and their names must not be null.", nameof(options));
            if (!Enum.IsDefined(track.Kind))
                throw new ArgumentOutOfRangeException(nameof(options), "Unknown track kind.");
        }

        parentDirectory = options.ParentDirectory;
        startedAt = options.Clock.GetLocalNow();
        fileSystem = options.FileSystem;
        onStopRequested = options.OnStopRequested;
        maxBlocks = options.MaxBlocks;
        ring = new RecordingRingBuffer(options.CapacityBlocks, tracks.Length);
        master = new RecordingMasterMixer(tracks.Length);
        writerThread = new Thread(RunWriter) { IsBackground = true, Name = "HwSoundMix.RecordingWriter" };
    }

    /// <summary>
    /// 録音を始め、ファイルの作成を待たずに戻る。設定の誤りは例外、作成の失敗は停止要求と停止結果で知らせる。
    /// </summary>
    public static RecordingSessionCore Start(RecordingSessionOptions options)
    {
        var session = new RecordingSessionCore(options);
        session.writerThread.Start();
        return session;
    }

    /// <summary>作成したセッションのフォルダ。まだ作っていなければnull。ログには出さないこと。</summary>
    public string? SessionDirectory => Volatile.Read(ref sessionDirectory);

    /// <summary>まだ書いていないブロック数。</summary>
    public int PendingBlocks => ring.Count;

    /// <summary>最初に起きた失敗。なければNone。</summary>
    public RecordingFailureKind Failure => (RecordingFailureKind)Volatile.Read(ref failure);

    /// <summary>書込スレッドが終わり、全ファイルを閉じたか。終わるまで次の録音を始めない。</summary>
    public bool IsWriterFinished => writerThread.Join(0);

    /// <summary>
    /// 音声スレッド用。全音源の1ブロックを並べて渡す。ロック、I/O、ヒープ割り当てはなく、例外も出さない。
    /// falseなら受け付けていない。受付はそのまま閉じ、以後も常にfalseを返す。
    /// 受付を閉じる呼び出しでは<see cref="RecordingSessionOptions.OnStopRequested"/>も呼ぶため、通知先も同じ制約を守ること。
    /// </summary>
    public bool TryEnqueueBlock(long blockIndex, ReadOnlySpan<float> packedSourceSamples)
    {
        // コピー中の印を先に立て、受付の状態を後で見る。停止側は逆順なので、どちらかが必ず相手に気づく。
        Interlocked.Exchange(ref enqueuing, 1);
        if (Volatile.Read(ref closed) != 0)
        {
            Volatile.Write(ref enqueuing, 0);
            return false;
        }

        RecordingFailureKind problem = RecordingFailureKind.None;
        if (blockIndex < 0 || packedSourceSamples.Length != tracks.Length * MixFormat.BlockFrames)
            problem = RecordingFailureKind.InvalidBlock;
        else if (blockIndex <= lastEnqueued)
            problem = RecordingFailureKind.NonMonotonicBlock;
        else if (!ring.TryWriteBlock(blockIndex, packedSourceSamples))
            problem = RecordingFailureKind.Overflow;
        else
            lastEnqueued = blockIndex;

        bool first = problem != RecordingFailureKind.None && TrySetFailure(problem, null);
        WakeWriter();
        Volatile.Write(ref enqueuing, 0);
        if (first)
            RequestStop(problem);
        return problem == RecordingFailureKind.None;
    }

    /// <summary>
    /// 受付を閉じ、受理済みの音を出し切ってファイルを確定する。期限（既定5秒）内に必ず戻る。
    /// <paramref name="waitForAudioInFlight"/>は、受付を閉じた後、残量を出し切る前に別のスレッドで1回だけ呼ぶ。
    /// 2回目以降の呼び出しは同じ停止の続きを待ち、渡した待機処理は使わない。
    /// </summary>
    public RecordingStopReport Stop(Action? waitForAudioInFlight = null, TimeSpan? timeout = null)
    {
        TimeSpan limit = timeout ?? DefaultStopTimeout;
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, TimeSpan.Zero, nameof(timeout));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit.TotalMilliseconds, int.MaxValue, nameof(timeout));
        long started = Stopwatch.GetTimestamp();

        lock (stopGate)
        {
            if (quiesce is null)
            {
                Volatile.Write(ref stopping, 1);
                Interlocked.Exchange(ref closed, 1);
                // 待機処理が戻らなくても期限を守れるよう、呼び出し元とは別のスレッドで待つ。
                quiesce = Task.Factory.StartNew(() => Quiesce(waitForAudioInFlight), CancellationToken.None,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
        }

        if (!quiesce.Wait(Remaining()) || !writerThread.Join(Remaining()))
            return new RecordingStopReport(RecordingStopOutcome.TimedOut, Failure, TimeoutErrorCode, null);

        var stats = new RecordingStats(totalBlocks == 0 ? null : startBlock, totalBlocks == 0 ? null : endBlock,
            totalBlocks, skippedBlocks, master.ClippedFrames);
        if ((quiesceError ?? closeError) is { } error)
            return new RecordingStopReport(RecordingStopOutcome.StopFailed, Failure, error.HResult, stats);
        if (Failure != RecordingFailureKind.None)
            return new RecordingStopReport(RecordingStopOutcome.SaveFailed, Failure,
                failureCode == 0 ? null : failureCode, stats);
        return new RecordingStopReport(RecordingStopOutcome.Succeeded, RecordingFailureKind.None, null, stats);

        TimeSpan Remaining()
        {
            TimeSpan left = limit - Stopwatch.GetElapsedTime(started);
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
    }

    /// <summary>まだ止めていなければ既定の期限で止める。終了未確認なら、書込スレッドが使うものは残す。</summary>
    public void Dispose()
    {
        TimeSpan limit = Volatile.Read(ref stopping) != 0 ? TimeSpan.Zero : DefaultStopTimeout;
        if (Stop(timeout: limit).Outcome != RecordingStopOutcome.TimedOut)
            wake.Dispose();
    }

    private void Quiesce(Action? waitForAudioInFlight)
    {
        try
        {
            waitForAudioInFlight?.Invoke();
        }
        catch (Exception ex)
        {
            quiesceError = ex;
        }

        var spin = new SpinWait();
        while (Volatile.Read(ref enqueuing) != 0)
            spin.SpinOnce();

        Volatile.Write(ref draining, 1);
        WakeWriter();
    }

    private bool TrySetFailure(RecordingFailureKind kind, Exception? error)
    {
        bool first = Interlocked.CompareExchange(ref failure, (int)kind, 0) == 0;
        if (first && error is not null)
            failureCode = error.HResult;
        Interlocked.Exchange(ref closed, 1);
        return first;
    }

    private void RequestStop(RecordingFailureKind kind)
    {
        if (Volatile.Read(ref stopping) != 0)
            return;
        try
        {
            onStopRequested?.Invoke(kind);
        }
        catch (Exception)
        {
            // 通知先の例外で、音声スレッドやファイルの後始末を止めない。失敗は停止結果にも残る。
        }
    }

    private void WakeWriter()
    {
        if (Interlocked.Exchange(ref sleeping, 0) != 0)
            wake.Set();
    }

    // ここから下は書込スレッドだけで動く。

    private void RunWriter()
    {
        RecordingFailureKind stage = RecordingFailureKind.CreateFailed;
        try
        {
            OpenFiles();
            stage = RecordingFailureKind.WriteFailed;
            WriteBlocks();
            stage = RecordingFailureKind.FinalizeFailed;
            if (Failure == RecordingFailureKind.None && quiesceError is null)
                FinishTracks();
        }
        catch (Exception ex)
        {
            Fail(stage, ex);
        }

        bool complete = Failure == RecordingFailureKind.None && quiesceError is null;
        if (!complete)
            TryRepairHeaders();
        CloseFiles();
        if (!complete || closeError is not null)
            return;

        try
        {
            Publish();
        }
        catch (Exception ex)
        {
            Fail(RecordingFailureKind.FinalizeFailed, ex);
        }
    }

    private void Fail(RecordingFailureKind kind, Exception? error)
    {
        // 後始末が固まっても期限を測り始められるよう、ファイルに触る前に知らせる。
        if (TrySetFailure(kind, error))
            RequestStop(kind);
    }

    private void OpenFiles()
    {
        string directory = CreateSessionDirectory();
        Volatile.Write(ref sessionDirectory, directory);
        fileNames = RecordingNames.BuildFileNames(tracks);
        foreach (string name in fileNames)
        {
            var writer = new WavTrackWriter(
                fileSystem.CreateFile(Path.Combine(directory, name + RecordingNames.PartSuffix)));
            writers.Add(writer); // ヘッダーで失敗しても閉じられるよう、先に登録する
            writer.WriteHeader();
        }
    }

    private string CreateSessionDirectory()
    {
        for (int attempt = 0; attempt < MaxFolderAttempts; attempt++)
        {
            string path = Path.Combine(parentDirectory, RecordingNames.SessionFolder(startedAt, attempt));
            if (fileSystem.TryCreateDirectory(path))
                return path;
        }
        throw new IOException("No unused session folder name is available.");
    }

    private void WriteBlocks()
    {
        while (true)
        {
            // 空かどうかより先に見る。立っていれば、受理済みのブロックはすべて公開されている。
            bool last = Volatile.Read(ref draining) != 0 || Failure != RecordingFailureKind.None;
            if (ring.TryPeek(out long blockIndex, out ReadOnlySpan<float> samples))
            {
                if (!WriteBlock(blockIndex, samples))
                    return;
                ring.Advance();
            }
            else if (last)
            {
                return;
            }
            else
            {
                Sleep();
            }
        }
    }

    private void Sleep()
    {
        Interlocked.Exchange(ref sleeping, 1);
        if (ring.Count == 0 && Volatile.Read(ref draining) == 0 && Failure == RecordingFailureKind.None)
            wake.WaitOne();
        Volatile.Write(ref sleeping, 0);
    }

    private bool WriteBlock(long blockIndex, ReadOnlySpan<float> samples)
    {
        long gap = totalBlocks == 0 ? 0 : blockIndex - endBlock - 1;
        if (gap >= maxBlocks - totalBlocks)
        {
            Fail(RecordingFailureKind.SizeLimit, null);
            return false;
        }

        if (totalBlocks == 0)
            startBlock = blockIndex;
        for (long i = 0; i < gap; i++)
        {
            for (int t = 0; t < tracks.Length; t++)
                writers[t + 1].WriteBlock(silence);
            if (master.PushSilence(masterBlock))
                writers[0].WriteBlock(masterBlock);
            endBlock++;
            totalBlocks++;
            skippedBlocks++;
        }

        for (int t = 0; t < tracks.Length; t++)
            writers[t + 1].WriteBlock(samples.Slice(t * MixFormat.BlockFrames, MixFormat.BlockFrames));
        if (master.Push(samples, masterBlock))
            writers[0].WriteBlock(masterBlock);
        endBlock = blockIndex;
        totalBlocks++;
        return true;
    }

    private void FinishTracks()
    {
        if (master.TryDrain(masterBlock))
            writers[0].WriteBlock(masterBlock);
        foreach (WavTrackWriter writer in writers)
        {
            writer.WriteHeader();
            writer.FlushToDisk();
        }
    }

    // 未完のファイルも、書けたところまで再生できるようにする。できなくても結果は変わらない。
    private void TryRepairHeaders()
    {
        try
        {
            if (master.TryDrain(masterBlock))
                writers[0].WriteBlock(masterBlock);
        }
        catch (Exception) { }

        foreach (WavTrackWriter writer in writers)
        {
            try { writer.WriteHeader(); }
            catch (Exception) { }
        }
    }

    private void CloseFiles()
    {
        foreach (WavTrackWriter writer in writers)
            Close(writer);
    }

    // 閉じられなかったファイルは、保存失敗ではなく停止失敗として報告する。
    private void Close(IDisposable file)
    {
        try { file.Dispose(); }
        catch (Exception ex) { closeError ??= ex; }
    }

    private void Publish()
    {
        string directory = sessionDirectory!;
        foreach (string name in fileNames)
            fileSystem.MoveFile(
                Path.Combine(directory, name + RecordingNames.PartSuffix), Path.Combine(directory, name));

        byte[] marker = new RecordingCompletionMarker(
            totalBlocks == 0 ? null : startBlock, totalBlocks == 0 ? null : endBlock,
            totalBlocks, skippedBlocks, fileNames).ToJson();
        string temporary = Path.Combine(directory, RecordingNames.MarkerTempFile);
        IRecordingFile file = fileSystem.CreateFile(temporary);
        try
        {
            file.WriteAt(0, marker);
            file.FlushToDisk();
        }
        finally
        {
            Close(file);
        }
        if (closeError is null)
            fileSystem.MoveFile(temporary, Path.Combine(directory, RecordingNames.MarkerFile));
    }
}
