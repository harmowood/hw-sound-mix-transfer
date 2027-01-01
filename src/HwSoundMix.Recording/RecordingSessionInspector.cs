using System.Text.Json;
using System.Text.Json.Serialization;
using HwSoundMix.Mixing;

namespace HwSoundMix.Recording;

/// <summary>完了マーカーの中身。相対ファイル名、形式、ブロック統計だけを持つ。</summary>
internal sealed record RecordingCompletionMarker(
    long? StartBlock, long? EndBlock, long TotalBlocks, long SkippedBlocks, string[] Files)
{
    private const int CurrentVersion = 1;

    // 項目の欠落、重複、nullを許さない。欠けた項目を、下の初期値で補って合格にしないため。
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };

    [JsonRequired] public int Version { get; init; } = CurrentVersion;
    [JsonRequired] public int SampleRate { get; init; } = MixFormat.SampleRate;
    [JsonRequired] public int Channels { get; init; } = WavFormat.Channels;
    [JsonRequired] public int BitsPerSample { get; init; } = WavFormat.BitsPerSample;
    [JsonRequired] public int BlockFrames { get; init; } = MixFormat.BlockFrames;

    public byte[] ToJson() => JsonSerializer.SerializeToUtf8Bytes(this, Json);

    public static RecordingCompletionMarker? Parse(byte[] json) =>
        JsonSerializer.Deserialize<RecordingCompletionMarker>(json, Json);

    // プロパティにするとJSONへ書き出されるため、メソッドにする。
    public bool IsConsistent() =>
        Version == CurrentVersion && SampleRate == MixFormat.SampleRate && Channels == WavFormat.Channels
        && BitsPerSample == WavFormat.BitsPerSample && BlockFrames == MixFormat.BlockFrames
        && TotalBlocks is >= 0 and <= WavFormat.MaxBlocks && SkippedBlocks >= 0
        && (TotalBlocks == 0
            ? StartBlock is null && EndBlock is null && SkippedBlocks == 0
            : StartBlock >= 0 && EndBlock - StartBlock == TotalBlocks - 1 && SkippedBlocks < TotalBlocks)
        && Files is { Length: >= 2 and <= MixFormat.MaxSources + 1 } && Files[0] == RecordingNames.MasterFile
        && Files.Skip(1).Select((name, i) => name is not null && RecordingNames.IsTrackFile(name, i + 1)).All(ok => ok)
        && Files.Distinct(StringComparer.OrdinalIgnoreCase).Count() == Files.Length;
}

public static class RecordingSessionInspector
{
    /// <summary>
    /// 完了したセッションか。完了マーカー、全WAVの存在とサイズとヘッダー、書きかけのファイルがないことを確かめる。
    /// 読めない場合もfalse。ファイルは変更しない。
    /// </summary>
    public static bool IsCompleteSession(string sessionDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionDir);
        try
        {
            string markerPath = Path.Combine(sessionDir, RecordingNames.MarkerFile);
            if (!File.Exists(markerPath)
                || Directory.EnumerateFiles(sessionDir)
                    .Any(f => f.EndsWith(RecordingNames.PartSuffix, StringComparison.OrdinalIgnoreCase)))
                return false;

            RecordingCompletionMarker? marker = RecordingCompletionMarker.Parse(File.ReadAllBytes(markerPath));
            return marker is not null && marker.IsConsistent()
                && marker.Files.All(name => IsCompleteTrack(sessionDir, name, marker.TotalBlocks));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    // 名前は検査済みで、区切り文字を含まない。マーカーの書き換えで、セッションの外のファイルを見に行かない。
    private static bool IsCompleteTrack(string directory, string name, long totalBlocks)
    {
        string path = Path.Combine(directory, name);
        if (!File.Exists(path))
            return false;

        long dataBytes = totalBlocks * WavFormat.BlockBytes;
        Span<byte> expected = stackalloc byte[WavFormat.HeaderBytes];
        Span<byte> actual = stackalloc byte[WavFormat.HeaderBytes];
        WavFormat.WriteHeader(expected, dataBytes);
        using FileStream stream = File.OpenRead(path);
        if (stream.Length != WavFormat.HeaderBytes + dataBytes)
            return false;
        stream.ReadExactly(actual);
        return actual.SequenceEqual(expected);
    }
}
