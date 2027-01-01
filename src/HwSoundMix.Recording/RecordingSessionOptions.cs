namespace HwSoundMix.Recording;

public sealed class RecordingSessionOptions
{
    /// <summary>利用者が選んだ親フォルダの絶対パス。この下にセッションごとのフォルダを作る。</summary>
    public required string ParentDirectory { get; init; }

    /// <summary>音源別トラック（1〜MixFormat.MaxSources本）。渡すサンプルはこの順に並べる。</summary>
    public required IReadOnlyList<RecordingTrackSpec> Tracks { get; init; }

    /// <summary>
    /// 録音を続けられなくなったときの停止要求。停止の開始前に失敗した場合に1回だけ、
    /// 音声スレッドか書込スレッドから呼ぶ。待たずに戻ること。この中でStopやDisposeを呼ばないこと。
    /// Startから戻る前に呼ばれることもある。
    /// </summary>
    public Action<RecordingFailureKind>? OnStopRequested { get; init; }

    /// <summary>書き込みの遅れを吸収するブロック数。既定の512は5.12秒分。</summary>
    public int CapacityBlocks { get; init; } = 512;

    public IRecordingFileSystem FileSystem { get; init; } = RealRecordingFileSystem.Instance;

    /// <summary>フォルダ名に使う時計。</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    internal long MaxBlocks { get; init; } = WavFormat.MaxBlocks;
}
