using HwSoundMix.Capture;
using HwSoundMix.Engine;
using HwSoundMix.Recording;

namespace HwSoundMix.App.Core;

public sealed partial class AppController
{
    private const string RecordingFailedNotice = "録音を続けられませんでした（未完ファイルが残っている可能性があります）";

    private string? recordingDirectory;
    private long nextRecordingGen;
    private long pendingRecordingStopGen;

    internal IRecordingFileSystem RecordingFileSystem { get; set; } = RealRecordingFileSystem.Instance;
    internal TimeProvider RecordingClock { get; set; } = TimeProvider.System;
    internal int RecordingCapacityBlocks { get; set; } = 512;
    internal Action<LiveRecordingHandle>? OnRecordingHandleCreated { get; set; }

    private Part? ActiveRecordingLocked => parts.FirstOrDefault(p => p.Kind == PartKind.Recording);
    private bool IsRecordingUnconfirmedLocked => unavailable.Any(p => p.Kind == PartKind.Recording);

    private bool CanBeginRecordingLocked =>
        !disposed && !isStarting && !isStopping && mode is AppMode.Checking or AppMode.Sending &&
        ActiveRecordingLocked is null && !IsRecordingUnconfirmedLocked;

    private bool CanStartRecordingLocked =>
        CanBeginRecordingLocked && recordingDirectory is not null && RecordableSourcesLocked().Any();

    /// <summary>録音の親フォルダ。進行中の録音は変えず、次の録音から使う。nullか空白なら未設定に戻す。</summary>
    public void SetRecordingDirectory(string? directoryPath)
    {
        lock (stateLock)
        {
            if (disposed)
                return;
            if (string.IsNullOrWhiteSpace(directoryPath))
                recordingDirectory = null;
            else if (Path.IsPathFullyQualified(directoryPath))
                recordingDirectory = directoryPath;
            else
                notice = "録音の保存先は、ドライブから始まるフォルダで指定してください。";
        }
    }

    /// <summary>取得中の全音源と全体ミックスの録音を始める。始められない理由は通知に出す。</summary>
    public void StartRecording()
    {
        Part p;
        MixEngine current;
        RecordingSource[] tracks;
        RecordingSessionOptions options;
        lock (stateLock)
        {
            if (!CanBeginRecordingLocked)
            {
                if (!disposed && IsRecordingUnconfirmedLocked)
                    notice = "前の録音の終了を確認できないため、録音を始められません。";
                return;
            }
            if (recordingDirectory is null)
            {
                notice = "録音の保存先を設定してから、録音を始めてください。";
                return;
            }
            tracks = [.. RecordableSourcesLocked()];
            if (tracks.Length == 0)
            {
                notice = "取得中の音源がないため、録音を始められません。";
                return;
            }

            long gen = ++nextRecordingGen;
            options = new RecordingSessionOptions
            {
                ParentDirectory = recordingDirectory,
                Tracks = [.. tracks.Select(t => t.Track)],
                OnStopRequested = _ => SignalRecordingStop(gen),
                CapacityBlocks = RecordingCapacityBlocks,
                FileSystem = RecordingFileSystem,
                Clock = RecordingClock
            };
            current = engine;
            p = ReserveLocked(PartKind.Recording);
            p.RecordingGen = gen;
        }
        OpenRecording(p, () =>
        {
            var handle = new LiveRecordingHandle(current, tracks, options);
            OnRecordingHandleCreated?.Invoke(handle);
            return handle;
        });
    }

    internal void StartRecording(IRecordingHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        Part p;
        lock (stateLock)
        {
            if (!CanBeginRecordingLocked) return;
            p = ReserveLocked(PartKind.Recording);
        }
        OpenRecording(p, () => handle);
    }

    private void OpenRecording(Part p, Func<IRecordingHandle> create)
    {
        if (Prepare(p, create, h => ((IRecordingHandle)h).Start(p.Permit)))
        {
            lock (stateLock) if (!p.Cancelled) p.Permit.TryActivate();
        }
    }

    /// <summary>録音だけを止める。送信、モニター出力、取得は続ける。完了は待たない。</summary>
    public void StopRecording()
    {
        lock (stateLock)
            if (ActiveRecordingLocked is { } p)
                RequestLocked(p, clock.GetTimestamp());
    }

    // 開始中の行も含める。除くと、音が届き始めても録音に入らない。
    private IEnumerable<RecordingSource> RecordableSourcesLocked()
    {
        foreach (SourceEntry s in sources)
        {
            if (s.RuntimeState is CaptureState.Starting or CaptureState.Running &&
                runtimeCaptures.TryGetValue(s.Id, out RuntimeCapture? rt) &&
                rt.InstanceVersion == s.InstanceVersion && !rt.Owner.Cancelled)
            {
                yield return new RecordingSource(rt.EngineSourceId, new RecordingTrackSpec(
                    s.Target.Kind == SourceKind.Microphone ? RecordingTrackKind.Microphone : RecordingTrackKind.App,
                    s.Name));
            }
        }
    }

    // 音声スレッドからも呼ばれる。ロック、割り当て、I/O、待機を入れない。期限は監視スレッドが始める。
    private void SignalRecordingStop(long gen)
    {
        long previous;
        do
        {
            previous = Volatile.Read(ref pendingRecordingStopGen);
            if (previous >= gen) return;
        } while (Interlocked.CompareExchange(ref pendingRecordingStopGen, gen, previous) != previous);
        monitorWake.Set();
    }

    private void PollRecordingLocked(long now)
    {
        // 終わった録音からの遅れた合図は、世代が違うので無視する。
        long gen = Volatile.Read(ref pendingRecordingStopGen);
        if (ActiveRecordingLocked is { Cancelled: false } p && p.RecordingGen != 0 && p.RecordingGen == gen)
            RequestLocked(p, now);

        // 期限に遅れた録音も、書込スレッドの終了を確かめられたら次の録音を許す。
        unavailable.RemoveWhere(x => x.Kind == PartKind.Recording && x.Finished is not null &&
            x.Handle is LiveRecordingHandle live && live.TryConfirmFinished());
    }

    // 期限内に後始末まで終えた保存失敗だけが対象。録音だけを終え、ほかは続ける。
    private bool TryKeepRunningAfterSaveFailureLocked(Part p, StopResult result)
    {
        if (p.Handle is not LiveRecordingHandle live)
            return false;
        bool saveFailed = result.Outcome == StopOutcome.Failed && live.SaveFailure is not null;
        RecordingSaveFailure failure = saveFailed
            ? live.SaveFailure!.Value : new(live.FailureKind, result.ErrorCode ?? 0);
        diagnostics?.TryRecord(new RecordingFailureEvent(DateTime.UtcNow,
            saveFailed ? RecordingStopOutcome.SaveFailed
                : result.Outcome == StopOutcome.Failed ? RecordingStopOutcome.StopFailed : RecordingStopOutcome.TimedOut,
            failure.Kind, failure.ErrorCode, mode));
        if (!saveFailed)
            return false;

        notice = RecordingFailedNotice + mode switch
        {
            AppMode.Sending => "。送信とモニター出力は継続中です。",
            AppMode.Checking => "。モニター出力は継続中です。",
            _ => "。"
        };
        return true;
    }
}
