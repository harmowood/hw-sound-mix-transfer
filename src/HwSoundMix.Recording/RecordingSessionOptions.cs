namespace HwSoundMix.Recording;

public sealed class RecordingSessionOptions
{
    /// <summary>利用者が選んだ親フォルダの絶対パス。この下にセッションごとのフォルダを作る。</summary>
    public required string ParentDirectory { get; init; }

    /// <summary>音源別トラック（1〜MixFormat.MaxSources本）。渡すサンプルはこの順に並べる。</summary>
    public required IReadOnlyList<RecordingTrackSpec> Tracks { get; init; }

    /// <summary>
    /// 録音を続けられなくなったときの停止要求。停止の開始前に失敗した場合に1回だけ、
    /// 音声スレッドか書込スレッドから呼ぶ。Startから戻る前に呼ばれることもある。
    /// 音声スレッドを止めないため、通知先ではヒープ割り当て、ロック、I/O、待機、例外を禁止する。
    /// StopやDisposeも呼ばず、事前に用意した合図を立てるだけにして、停止は別のスレッドで行うこと。
    /// 例外は無視するが、発生させると割り当てと遅れが生じる。
    /// </summary>
    public Action<RecordingFailureKind>? OnStopRequested { get; init; }

    /// <summary>書き込みの遅れを吸収するブロック数。既定の512は5.12秒分。</summary>
    public int CapacityBlocks { get; init; } = 512;

    public IRecordingFileSystem FileSystem { get; init; } = RealRecordingFileSystem.Instance;

    /// <summary>フォルダ名に使う時計。</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    internal long MaxBlocks { get; init; } = WavFormat.MaxBlocks;
}
