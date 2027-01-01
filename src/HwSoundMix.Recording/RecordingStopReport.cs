namespace HwSoundMix.Recording;

public enum RecordingStopOutcome
{
    /// <summary>全トラックを.wavに確定し、完了マーカーを作った。</summary>
    Succeeded,

    /// <summary>保存に失敗したが、全ファイルを閉じて書込スレッドの終了を確認した。完了マーカーはない。</summary>
    SaveFailed,

    /// <summary>ファイルを閉じる処理か、音声コピーの完了待ちに失敗した。完了マーカーはない。</summary>
    StopFailed,

    /// <summary>期限内に終了を確認できなかった。もう一度Stopを呼ぶと、続きを待てる。</summary>
    TimedOut
}

public enum RecordingFailureKind
{
    None,

    /// <summary>書き込みが追いつかず、リングバッファーが満杯になった。</summary>
    Overflow,

    /// <summary>ブロックの長さが違う、または番号が負。</summary>
    InvalidBlock,

    /// <summary>ブロック番号が前回以下だった。</summary>
    NonMonotonicBlock,

    /// <summary>WAVの4 GB上限に達した。</summary>
    SizeLimit,

    /// <summary>フォルダかファイルを作れなかった。</summary>
    CreateFailed,

    /// <summary>書き込み中のI/O例外（ディスク満杯など）。</summary>
    WriteFailed,

    /// <summary>ヘッダーの確定、ディスクへの書き出し、名前の変更、完了マーカーの作成のいずれかに失敗した。</summary>
    FinalizeFailed
}

/// <summary>全トラック共通のブロック統計。1ブロックも書いていなければ、開始と終了はnull。</summary>
public readonly record struct RecordingStats(
    long? StartBlock, long? EndBlock, long TotalBlocks, long SkippedBlocks, long MasterClippedFrames);

/// <summary>
/// 停止の結果。例外の文言には絶対パスが入ることがあるため、エラーコード（HRESULT）だけを渡す。
/// 終了未確認（TimedOut）では、書込スレッドがまだ更新するためStatsはnull。
/// </summary>
public sealed record RecordingStopReport(
    RecordingStopOutcome Outcome, RecordingFailureKind Failure, int? ErrorCode, RecordingStats? Stats);
