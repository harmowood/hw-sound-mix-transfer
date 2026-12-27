namespace HwSoundMix.TestTone;

public static class FailureCodes
{
    public const string NoSignal = "NO_SIGNAL";
    public const string Segments = "SEGMENTS";
    public const string Noise = "NOISE";
    public const string ToneLength = "TONE_LEN";
    public const string GapLength = "GAP_LEN";
    public const string Tail = "TAIL";
    public const string Frequency = "FREQ";
    public const string Distort = "DISTORT";
}

public sealed record SegmentAnalysis(
    int StartMs,
    int LengthMs,
    double? FrequencyHz,
    double? ResidualDb);

public sealed record ChannelAnalysis(
    IReadOnlyList<string> Codes,
    double LevelDbfs,
    double? QuietDb,
    int? GapMs,
    double? TailSec,
    IReadOnlyList<SegmentAnalysis> Segments)
{
    public bool Passed => Codes.Count == 0;
}

public sealed record AnalysisResult(
    int SampleRate,
    IReadOnlyList<ChannelAnalysis> Channels)
{
    public bool Passed => Channels.Count > 0 && Channels.All(c => c.Passed);
}
