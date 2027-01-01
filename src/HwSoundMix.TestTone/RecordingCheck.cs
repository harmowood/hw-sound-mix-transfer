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
    long? MaxDriftSamples, double? SumLeakDbfs, TrackMeasurement[] Tracks, string[] Codes,
    string? ReferenceTrack, double? ExcludedSourceDbfs)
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
        var trackComponents = new Complex[tracks.Length][];
        for (int i = 0; i < tracks.Length; i++)
        {
            string name = marker.Files[i];
            using var stream = Open(directory, name);
            CheckHeader(stream, samples);
            bool measure = exclude > 0 && i != 0;
            var (start, end, components) = RecordingSignal.Scan(stream, samples, o, measure);
            if (start is null || end is null) codes.Add("MISSING_SYNC");
            trackComponents[i] = components;
            // 表示名には個人名が含まれ得る。番号と種類だけ残し、実名も親フォルダも渡さない。
            string label = i == 0 ? name : name[..7] + "redacted.wav";
            tracks[i] = new(label, samples, start, end, null, null, null);
        }

        // 全体で位相が打ち消し合った場合も、両端がそろう同じ音源を基準に比較する。
        var reference = tracks.FirstOrDefault(t => t.StartSample.HasValue && t.EndSample.HasValue);
        for (int i = 0; i < tracks.Length; i++)
        {
            var track = tracks[i] with
            {
                StartDriftSamples = tracks[i].StartSample - reference?.StartSample,
                EndDriftSamples = tracks[i].EndSample - reference?.EndSample
            };
            if (Math.Abs(track.StartDriftSamples ?? 0) > o.MaxDriftSamples ||
                Math.Abs(track.EndDriftSamples ?? 0) > o.MaxDriftSamples) codes.Add("DRIFT");
            tracks[i] = track;
        }

        double? excludedSourceDbfs = null, sumDb = null;
        if (exclude > 0)
        {
            var (first, count) = SteadyWindows(tracks, o.SyncMs, trackComponents[exclude].Length);
            if (count == 0) codes.Add("NO_LEAK_WINDOW");
            else
            {
                excludedSourceDbfs = PeakDb(trackComponents[exclude].AsSpan(first, count));
                if (excludedSourceDbfs is null or < -60) codes.Add("WEAK_EXCLUDED_SOURCE");
                var sum = new Complex[count];
                for (int i = 1; i < tracks.Length; i++)
                {
                    if (i == exclude) continue;
                    var windows = trackComponents[i].AsSpan(first, count);
                    double? leak = PeakDb(windows);
                    tracks[i] = tracks[i] with { LeakDbfs = leak };
                    if (leak > o.MaxLeakDb) codes.Add("LEAK");
                    // 各窓の位相を保って加算し、時間の違うピークは合成しない。
                    for (int w = 0; w < count; w++) sum[w] += windows[w];
                }
                sumDb = PeakDb(sum);
                if (sumDb > o.MaxLeakDb) codes.Add("SUM_LEAK");
            }
        }
        return new(codes.Count == 0 ? "pass" : "fail", samples, marker.SkippedBlocks,
            tracks.Max(t => t.MaxDriftSamples), sumDb, tracks, [.. codes], reference?.File, excludedSourceDbfs);
    }

    // 全体の同期音が打ち消されても比較できるよう、音源別の共通区間だけを使う。
    private static (int First, int Count) SteadyWindows(TrackMeasurement[] tracks, int syncMs, int windowCount)
    {
        const int size = RecordingSignal.LeakWindow;
        var sources = tracks.Skip(1);
        if (!sources.All(t => t.StartSample.HasValue && t.EndSample.HasValue)) return default;
        long start = sources.Max(t => t.StartSample!.Value) + Math.Max(size, (long)syncMs * 48);
        long end = sources.Min(t => t.EndSample!.Value) - size;
        if (end < start + size) return default;
        int first = (int)((start + size - 1) / size);
        int last = (int)Math.Min(windowCount - 1, end / size - 1);
        return first > last ? default : (first, last - first + 1);
    }

    // 完全な無音 (-∞) は JSON 数値で表せないため null とする。
    private static double? PeakDb(ReadOnlySpan<Complex> components)
    {
        double peak = 0;
        foreach (var value in components) peak = Math.Max(peak, value.Magnitude);
        return peak == 0 ? null : 20 * Math.Log10(peak);
    }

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
