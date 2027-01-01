namespace HwSoundMix.TestTone;

public sealed record ToneSegment(int StartMs, int LengthMs, double? FrequencyHz, double? ResidualDb);

public sealed record ChannelAnalysis(
    IReadOnlyList<string> Codes, double LevelDbfs, double? QuietDb, int? GapMs, double? TailSec,
    IReadOnlyList<ToneSegment> Segments)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ObservedLoss? Loss { get; init; }
}

public static class ToneAnalyzer
{
    public const int MaxRepeat = 30;
    private const int EdgeExclusionMs = 20;
    private const double MinimumRms = 1e-6;

    public static ChannelAnalysis Analyze(ReadOnlySpan<float> samples, int sampleRate, double minTail = 0, int repeat = 1)
    {
        if (sampleRate is not (44_100 or 48_000))
            throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (!double.IsFinite(minTail) || minTail < 0)
            throw new ArgumentOutOfRangeException(nameof(minTail));

        if (repeat is < 1 or > MaxRepeat)
            throw new ArgumentOutOfRangeException(nameof(repeat));

        double[] rms = MeasureRms(samples, sampleRate);
        double peak = rms.Length == 0 ? MinimumRms : rms.Max();
        double level = 20 * Math.Log10(peak);
        if (level < -55)
            return new(["NO_SIGNAL"], level, null, null, null, []);

        var codes = new List<string>();
        List<ToneSegment> segments = FindSegments(rms, peak / 2);
        if (repeat > 1)
        {
            // 無音置換で分かれた有音をまとめる。中の全サンプルは参照波形と照合する。
            List<ToneSegment> tones = [];
            foreach (var segment in segments)
            {
                if (tones.Count > 0 && segment.StartMs - EndMs(tones[^1]) <= 30)
                    tones[^1] = tones[^1] with { LengthMs = EndMs(segment) - tones[^1].StartMs };
                else
                    tones.Add(segment);
            }
            double? quiet = MeasureQuiet(rms, tones, peak);
            // 無音置換の外に残ったフェードも雑音に見えるため、区間数が合えば波形照合を優先する。
            if (tones.Count == 2 * repeat)
                return RepeatAnalyzer.Analyze(samples, sampleRate, minTail, tones, level, quiet);
            if (quiet > -50) codes.Add("NOISE");
            codes.Add("SEGMENTS");
            return new(codes, level, quiet, null, null, tones);
        }

        if (segments.Count != 2)
            codes.Add("SEGMENTS");

        double? quietDb = MeasureQuiet(rms, segments, peak);
        if (quietDb > -50)
            codes.Add("NOISE");
        if (segments.Count != 2)
            return new(codes, level, quietDb, null, null, segments);

        if (segments.Any(segment => Math.Abs(segment.LengthMs - 992) > 5))
            codes.Add("TONE_LEN");
        int gap = segments[1].StartMs - EndMs(segments[0]);
        if (Math.Abs(gap - 1008) > 5)
            codes.Add("GAP_LEN");

        long tailSampleMilliseconds = Math.Max(0, 1000L * samples.Length - (long)EndMs(segments[1]) * sampleRate);
        double tail = tailSampleMilliseconds / (1000.0 * sampleRate);
        if (tail < minTail)
            codes.Add("TAIL");

        bool badFrequency = false;
        bool distorted = false;
        for (int i = 0; i < segments.Count; i++)
        {
            ToneSegment segment = segments[i];
            int start = SampleAt(segment.StartMs + EdgeExclusionMs, sampleRate);
            int end = SampleAt(EndMs(segment) - EdgeExclusionMs, sampleRate);
            if (end - start >= 3)
            {
                (double? frequency, double? residual) = SineFit.Measure(samples[start..end], sampleRate);
                segment = segment with { FrequencyHz = frequency, ResidualDb = residual };
                segments[i] = segment;
            }

            int expectedHz = i == 0 ? 440 : 880;
            if (segment.FrequencyHz is not double hz || Math.Abs(hz - expectedHz) > 1)
                badFrequency = true;
            if (segment.ResidualDb > -40)
                distorted = true;
        }

        if (badFrequency)
            codes.Add("FREQ");
        if (distorted)
            codes.Add("DISTORT");

        return new(codes, level, quietDb, gap, tail, segments);
    }

    private static double[] MeasureRms(ReadOnlySpan<float> samples, int rate)
    {
        var rms = new double[((long)samples.Length * 1000 + rate - 1) / rate];
        int width = rate / 100;
        int left = 0;
        int right = 0;
        double power = 0;

        for (int ms = 0; ms < rms.Length; ms++)
        {
            int start = SampleAt(ms, rate) - width / 2;
            int end = Math.Min(start + width, samples.Length);
            while (right < end)
            {
                double sample = samples[right++];
                power += sample * sample;
            }
            while (left < start)
            {
                double sample = samples[left++];
                power -= sample * sample;
            }
            rms[ms] = Math.Sqrt(Math.Max(MinimumRms * MinimumRms, power / width));
        }
        return rms;
    }

    private static List<ToneSegment> FindSegments(ReadOnlySpan<double> rms, double threshold)
    {
        var segments = new List<ToneSegment>();
        int start = 0;
        while (start < rms.Length)
        {
            if (rms[start] < threshold)
            {
                start++;
                continue;
            }
            int end = start + 1;
            while (end < rms.Length && rms[end] >= threshold)
                end++;
            segments.Add(new(start, end - start, null, null));
            start = end;
        }
        return segments;
    }

    private static double? MeasureQuiet(double[] rms, List<ToneSegment> segments, double peak)
    {
        double quiet = 0;
        int start = 0;
        foreach (ToneSegment segment in segments)
        {
            int end = Math.Max(0, segment.StartMs - EdgeExclusionMs);
            for (; start < end; start++)
                quiet = Math.Max(quiet, rms[start]);
            start = EndMs(segment) + EdgeExclusionMs;
        }
        for (; start < rms.Length; start++)
            quiet = Math.Max(quiet, rms[start]);
        return quiet > 0 ? 20 * Math.Log10(quiet / peak) : null;
    }

    private static int EndMs(ToneSegment segment) => segment.StartMs + segment.LengthMs;

    private static int SampleAt(int ms, int rate) => (int)(((long)ms * rate + 500) / 1000);
}
