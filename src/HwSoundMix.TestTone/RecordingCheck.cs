using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;

namespace HwSoundMix.TestTone;

public sealed record RecordingCheckOptions(double SyncFreq = 1000, int SyncMs = 100, long MaxDriftSamples = 0,
    string? ExcludeTrack = null, double? ExcludeFreq = null, double MaxLeakDb = -96);

public sealed record TrackMeasurement(string File, long TotalSamples, long? StartSample, long? EndSample,
    long? StartDriftSamples, long? EndDriftSamples, double? LeakDbfs)
{
    public double? StartDriftMs => StartDriftSamples / 48.0;
    public double? EndDriftMs => EndDriftSamples / 48.0;
    public long? MaxDriftSamples => StartDriftSamples is long a && EndDriftSamples is long b
        ? Math.Max(Math.Abs(a), Math.Abs(b)) : null;
    public double? MaxDriftMs => MaxDriftSamples / 48.0;
}

public sealed record RecordingReport(string Result, long TotalSamples, long SkippedBlocks,
    long? MaxDriftSamples, double? SumLeakDbfs, TrackMeasurement[] Tracks, string[] Codes)
{
    public int Schema => 1;
    public int SampleRate => 48000;
    public double? MaxDriftMs => MaxDriftSamples / 48.0;
}

/// <summary>録音側の判定やサンプル変換に依存せず、完了したセッションを読み取り専用で検査する。</summary>
public static class RecordingCheck
{
    private sealed record Marker(int Version, int SampleRate, int Channels, int BitsPerSample, int BlockFrames,
        long? StartBlock, long? EndBlock, long TotalBlocks, long SkippedBlocks, string[] Files);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };

    public static RecordingReport Analyze(string directory, RecordingCheckOptions? options = null)
    {
        var o = options ?? new();
        if (!(o.SyncFreq > 0 && o.SyncFreq < 24000) || o.SyncMs is < 1 or > 10000 ||
            o.SyncFreq * o.SyncMs < 1000 || (24000 - o.SyncFreq) * o.SyncMs < 1000 ||
            o.MaxDriftSamples < 0 || !double.IsFinite(o.MaxLeakDb) ||
            (o.ExcludeTrack is null) != (o.ExcludeFreq is null) ||
            (o.ExcludeFreq is double hz && !(hz > 0 && hz < 24000)))
            throw new ArgumentException("Invalid recording options.");

        Marker marker = ReadMarker(directory);
        long samples = marker.TotalBlocks * 480;
        int exclude = o.ExcludeTrack is null ? -1 : Array.IndexOf(marker.Files, o.ExcludeTrack);
        if (o.ExcludeTrack is not null && (exclude < 1 || marker.Files.Length < 3))
            throw new ArgumentException("Expected one source and at least one remaining source.");

        var tracks = new TrackMeasurement[marker.Files.Length];
        var codes = new HashSet<string>();
        Complex sum = Complex.Zero;
        for (int i = 0; i < tracks.Length; i++)
        {
            string name = marker.Files[i];
            using var stream = Open(directory, name);
            CheckHeader(stream, samples);
            bool measureLeak = exclude > 0 && i != 0 && i != exclude;
            var (start, end, component) = RecordingSignal.Scan(stream, samples, o, measureLeak);
            if (start is null || end is null) codes.Add("MISSING_SYNC");
            sum += component;
            // 表示名には個人名が含まれ得る。番号と種類だけ残し、実名も親フォルダも渡さない。
            string label = i == 0 ? name : name[..7] + "redacted.wav";
            var track = new TrackMeasurement(label, samples, start, end,
                start - (i == 0 ? start : tracks[0].StartSample),
                end - (i == 0 ? end : tracks[0].EndSample), measureLeak ? Db(component) : null);
            if (Math.Abs(track.StartDriftSamples ?? 0) > o.MaxDriftSamples ||
                Math.Abs(track.EndDriftSamples ?? 0) > o.MaxDriftSamples) codes.Add("DRIFT");
            if (track.LeakDbfs > o.MaxLeakDb) codes.Add("LEAK");
            tracks[i] = track;
        }

        // DFT は線形なので、複素数のまま合計すればサンプル和の DFT と等しい。
        double? sumDb = exclude > 0 ? Db(sum) : null;
        if (sumDb > o.MaxLeakDb) codes.Add("SUM_LEAK");
        long? max = tracks.Any(t => t.MaxDriftSamples is null) ? null : tracks.Max(t => t.MaxDriftSamples);
        return new(codes.Count == 0 ? "pass" : "fail", samples, marker.SkippedBlocks, max, sumDb, tracks, [.. codes]);
    }

    // 完全な無音 (-∞) は JSON 数値で表せないため null とする。
    private static double? Db(Complex value) => value == Complex.Zero ? null : 20 * Math.Log10(value.Magnitude);

    private static FileStream Open(string directory, string name)
    {
        string path = Path.Combine(directory, name);
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Unexpected link.");
        return File.OpenRead(path);
    }

    private static Marker ReadMarker(string directory)
    {
        using var stream = Open(directory, "session.complete.json");
        if (stream.Length > 65536) throw new InvalidDataException("Oversized marker.");
        var m = JsonSerializer.Deserialize<Marker>(stream, Json);
        if (m is not { Version: 1, SampleRate: 48000, Channels: 1, BitsPerSample: 16, BlockFrames: 480,
                Files.Length: >= 2 and <= 17 } || m.Files[0] != "00_master.wav" ||
            m.TotalBlocks < 0 || m.TotalBlocks > (uint.MaxValue - 36) / 960 ||
            m.SkippedBlocks < 0 || (m.TotalBlocks == 0
                ? m.StartBlock != null || m.EndBlock != null || m.SkippedBlocks != 0
                : m.StartBlock is null or < 0 || m.EndBlock is null or < 0 ||
                  m.EndBlock - m.StartBlock != m.TotalBlocks - 1 || m.SkippedBlocks >= m.TotalBlocks))
            throw new InvalidDataException("Invalid marker.");

        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < m.Files.Length; i++)
        {
            string name = m.Files[i];
            if (name is null || !expected.Add(name) || name.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0 ||
                name.Any(char.IsControl) || !name.EndsWith(".wav", StringComparison.Ordinal) ||
                (i > 0 && (name.Length <= 11 || !name.StartsWith(FormattableString.Invariant($"{i:D2}_"), StringComparison.Ordinal)
                    || name[3..7] is not ("app_" or "mic_"))))
                throw new InvalidDataException("Invalid track list.");
        }
        foreach (string path in Directory.EnumerateFiles(directory))
            if (path.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
                (path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) && !expected.Remove(Path.GetFileName(path))))
                throw new InvalidDataException("Incomplete or unexpected track.");
        if (expected.Count != 0) throw new InvalidDataException("Missing track.");
        return m;
    }

    // 本アプリの v1 は fmt と data の 2 チャンクだけを持つ。
    private static void CheckHeader(Stream stream, long samples)
    {
        Span<byte> h = stackalloc byte[44];
        stream.ReadExactly(h);
        if (stream.Length != 44 + samples * 2 || !h[..4].SequenceEqual("RIFF"u8) ||
            BinaryPrimitives.ReadUInt32LittleEndian(h[4..]) != stream.Length - 8 ||
            !h[8..16].SequenceEqual("WAVEfmt "u8) || BinaryPrimitives.ReadUInt32LittleEndian(h[16..]) != 16 ||
            BinaryPrimitives.ReadUInt16LittleEndian(h[20..]) != 1 || BinaryPrimitives.ReadUInt16LittleEndian(h[22..]) != 1 ||
            BinaryPrimitives.ReadUInt32LittleEndian(h[24..]) != 48000 || BinaryPrimitives.ReadUInt32LittleEndian(h[28..]) != 96000 ||
            BinaryPrimitives.ReadUInt16LittleEndian(h[32..]) != 2 || BinaryPrimitives.ReadUInt16LittleEndian(h[34..]) != 16 ||
            !h[36..40].SequenceEqual("data"u8) || BinaryPrimitives.ReadUInt32LittleEndian(h[40..]) != samples * 2)
            throw new InvalidDataException("Invalid PCM track.");
    }
}
