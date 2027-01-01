using System.Diagnostics;
using HwSoundMix.Engine;
using HwSoundMix.Mixing;
using HwSoundMix.Recording;

namespace HwSoundMix.App.Core;

/// <summary>録音開始時に選んだ音源。世代まで一致する間だけ、その音源の音を書く。</summary>
internal readonly record struct RecordingSource(SourceId Id, RecordingTrackSpec Track);

internal readonly record struct RecordingSaveFailure(RecordingFailureKind Kind, int ErrorCode);

/// <summary>
/// 合成スレッドの取得音を、送信と同じ許可の下で録音コアへ渡す。1回の録音に1つ。
/// </summary>
internal sealed class LiveRecordingHandle : IRecordingHandle, IMixRecordingSink
{
    private const int GenericFailure = unchecked((int)0x80004005);

    private readonly MixEngine engine;
    private readonly RecordingSource[] sources;
    private readonly RecordingSessionOptions options;
    private readonly float[] packed;
    private TransferPermit? permit;
    private RecordingSessionCore? core;
    private Task? quiesce;

    public LiveRecordingHandle(MixEngine engine, RecordingSource[] sources, RecordingSessionOptions options)
    {
        this.engine = engine;
        this.sources = sources;
        this.options = options;
        packed = new float[sources.Length * MixFormat.BlockFrames];
    }

    /// <summary>後始末まで終わった保存失敗。送信とモニター出力は続けてよい。Stopから戻った後に読む。</summary>
    public RecordingSaveFailure? SaveFailure { get; private set; }

    /// <summary>録音コアで最初に起きた失敗。</summary>
    public RecordingFailureKind FailureKind => core?.Failure ?? SaveFailure?.Kind ?? RecordingFailureKind.None;

    internal string? SessionDirectory => core?.SessionDirectory;
    internal Action<RecordingFailureKind>? StopRequest => options.OnStopRequested;
    internal TimeSpan StopTimeout { get; set; } = RecordingSessionCore.DefaultStopTimeout;

    /// <summary>許可を得てから録音コアへ渡すまでの間に割り込む、テスト用の処理。</summary>
    internal Action? OnBeforeEnqueueForTests { get; set; }

    public void Start(ITransferPermit transferPermit)
    {
        permit = (TransferPermit)transferPermit;
        if (permit.IsRevoked())
            return;
        try
        {
            core = RecordingSessionCore.Start(options);
        }
        catch (Exception ex)
        {
            // 録音を始められなくても、送信とモニター出力は止めない。
            SaveFailure = new(RecordingFailureKind.CreateFailed, ex.HResult);
            options.OnStopRequested?.Invoke(RecordingFailureKind.CreateFailed);
            return;
        }
        engine.SetRecordingSink(this);
    }

    public void OnBlock(long blockIndex, ReadOnlySpan<float> inputBuffer, ReadOnlySpan<int> sourceGenerations)
    {
        if (!permit!.TryBegin())
            return;
        try
        {
            OnBeforeEnqueueForTests?.Invoke();
            for (int t = 0; t < sources.Length; t++)
            {
                SourceId id = sources[t].Id;
                Span<float> track = packed.AsSpan(t * MixFormat.BlockFrames, MixFormat.BlockFrames);
                if (sourceGenerations[id.Slot] == id.Generation)
                    inputBuffer.Slice(id.Slot * MixFormat.BlockFrames, MixFormat.BlockFrames).CopyTo(track);
                else
                    track.Clear(); // 失われた音源は無音で埋める。同じ場所に入った別の音源は混ぜない
            }
            core!.TryEnqueueBlock(blockIndex, packed);
        }
        catch (Exception)
        {
            // 欠けたブロックを成功扱いにしない。不正な番号を渡し、録音だけを保存失敗として閉じる。
            core!.TryEnqueueBlock(-1, packed);
        }
        finally
        {
            permit.End();
        }
    }

    /// <summary>許可の取り消し後に呼ぶ。期限内に必ず戻る。</summary>
    public StopResult Stop()
    {
        long started = Stopwatch.GetTimestamp();
        engine.ClearRecordingSink(this);
        if (core is not { } session)
            return SaveFailure is { } failure ? new(StopOutcome.Failed, failure.ErrorCode) : StopResult.Success;

        // 録音コアの受付は、許可済みのブロックがすべて届いてから閉じる。先に閉じると最後のブロックを失う。
        // 期限を過ぎても待ち続け、コピーが終わりしだい書込スレッドに確定させる。
        quiesce ??= Task.Factory.StartNew(() =>
        {
            permit!.WaitForTransfers();
            session.Stop(timeout: TimeSpan.Zero);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        if (!quiesce.Wait(Remaining()))
            return StopResult.Timeout;

        RecordingStopReport report = session.Stop(timeout: Remaining());
        switch (report.Outcome)
        {
            case RecordingStopOutcome.Succeeded:
                return StopResult.Success;
            case RecordingStopOutcome.SaveFailed:
                SaveFailure = new(report.Failure, report.ErrorCode ?? 0);
                return new(StopOutcome.Failed, report.ErrorCode ?? GenericFailure);
            case RecordingStopOutcome.StopFailed:
                return new(StopOutcome.Failed, report.ErrorCode ?? GenericFailure);
            default:
                return StopResult.Timeout;
        }

        TimeSpan Remaining()
        {
            TimeSpan left = StopTimeout - Stopwatch.GetElapsedTime(started);
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
    }

    /// <summary>待たずに、書込スレッドの終了を確かめて資源を放す。終わるまで次の録音を始めない。</summary>
    public bool TryConfirmFinished()
    {
        if (core is not { } session)
            return true;
        if (quiesce is not { IsCompleted: true }
            || session.Stop(timeout: TimeSpan.Zero).Outcome == RecordingStopOutcome.TimedOut)
            return false;
        session.Dispose();
        return true;
    }

    // 終了を確認できない間は、書込スレッドが使うものを残す。
    public void Dispose() => TryConfirmFinished();
}
