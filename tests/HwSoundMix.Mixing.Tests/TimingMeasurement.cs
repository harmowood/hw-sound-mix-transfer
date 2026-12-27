namespace HwSoundMix.Mixing.Tests;

internal enum GapKind { Silence, Skip, Repeat }
internal readonly record struct Gap(GapKind Kind, int RecordingFrame, int Frames);
internal sealed record Timing(int DelayFrames, List<Gap> Gaps, bool Complete)
{
    public bool Passed => Complete && DelayFrames is >= 0 and <= 1440 && Gaps.Count == 0;
}

internal static class TimingMeasurement
{
    private const int Window = 240;
    private const int Search = 960;

    // A known, non-periodic sequence distinguishes even whole-block edits.
    public static float[] Probe()
    {
        var samples = new float[MixFormat.SampleRate];
        var random = new Random(14);
        for (int i = 0; i < samples.Length; i += 4)
            samples.AsSpan(i, 4).Fill(random.Next(2) == 0 ? -0.2f : 0.2f);
        return samples;
    }

    // sentFrame is on the recording timeline, from a shared clock or reference channel.
    public static Timing Measure(ReadOnlySpan<float> recording, int sentFrame)
    {
        float[] probe = Probe();
        int start = 0;
        while (start + Window <= recording.Length &&
            Correlation(recording.Slice(start, Window), probe.AsSpan(0, Window)) < 0.8)
            start++;
        if (start + Window > recording.Length)
            throw new ArgumentException("Timing marker not found.", nameof(recording));

        // The threshold can be crossed one frame before the correlation peak.
        double best = Correlation(recording.Slice(start, Window), probe.AsSpan(0, Window));
        int first = start;
        for (int i = first + 1; i <= first + 2 && i + Window <= recording.Length; i++)
        {
            double score = Correlation(recording.Slice(i, Window), probe.AsSpan(0, Window));
            if (score > best)
                (best, start) = (score, i);
        }

        // A half-frame offset can put the best integer match just before transmission.
        if (start == sentFrame - 1 && start + Window < recording.Length &&
            Correlation(recording.Slice(sentFrame, Window), probe.AsSpan(0, Window)) >= 0.8)
            start = sentFrame;

        double energy = 0;
        foreach (double sample in recording.Slice(start, Window))
            energy += sample * sample;
        double quietLimit = 0.05 * Math.Sqrt(energy / Window);

        var gaps = new List<Gap>();
        int expected = Window;
        int unmatched = 0;
        int pos = start + Window;
        while (pos < recording.Length && expected < probe.Length)
        {
            // Leave room for the local search even when the two clocks end out of step.
            int count = Math.Min(Window, Math.Min(recording.Length - pos, probe.Length - expected - 2));
            if (count < 48)
                break;
            var block = recording.Slice(pos, count);
            var silence = FindSilence(recording, pos, count, quietLimit);
            if (silence is Gap gap)
            {
                gaps.Add(gap);
                int end = gap.RecordingFrame + gap.Frames;
                expected += end - pos;
                pos = end;
                continue;
            }

            int found = Locate(block, probe, expected, 2);
            if (found < 0)
                found = Locate(block, probe, expected, Search);
            if (found < 0)
            {
                // A window straddling a jump can contain two different offsets.
                if (++unmatched > 1)
                    return new(start - sentFrame, gaps, false);
                pos += count;
                expected += count;
                continue;
            }

            int jump = found - expected;
            if (Math.Abs(jump) > 2)
                gaps.Add(new(jump > 0 ? GapKind.Skip : GapKind.Repeat, pos, Math.Abs(jump)));
            else if (unmatched != 0)
                return new(start - sentFrame, gaps, false);
            unmatched = 0;
            expected = found + count;
            pos += count;
        }

        // 200 ppm over one second can leave ten reference frames beyond a nominal recording.
        int tail = Math.Min(recording.Length - pos, probe.Length - expected);
        int tolerance = pos + tail - start >= probe.Length ? 10 : 8;
        bool complete = unmatched == 0 && expected + tail >= probe.Length - tolerance;
        return new(start - sentFrame, gaps, complete);
    }

    private static Gap? FindSilence(ReadOnlySpan<float> samples, int pos, int count, double limit)
    {
        int i = pos;
        while (i < pos + count)
        {
            if (Math.Abs(samples[i++]) > limit)
                continue;
            int begin = i - 1;
            while (i < samples.Length && Math.Abs(samples[i]) <= limit)
                i++;
            if (i - begin >= 48)
                return new(GapKind.Silence, begin, i - begin);
        }
        return null;
    }

    private static int Locate(ReadOnlySpan<float> block, float[] probe, int expected, int radius)
    {
        int best = -1;
        double score = 0.75;
        for (int i = Math.Max(0, expected - radius); i <= Math.Min(probe.Length - block.Length, expected + radius); i++)
        {
            double similarity = Correlation(block, probe.AsSpan(i, block.Length));
            if (similarity > score)
                (score, best) = (similarity, i);
        }
        return best;
    }

    private static double Correlation(ReadOnlySpan<float> block, ReadOnlySpan<float> reference)
    {
        double dot = 0, energy = 0, referenceEnergy = 0;
        for (int i = 0; i < block.Length; i++)
        {
            dot += block[i] * reference[i];
            energy += block[i] * block[i];
            referenceEnergy += reference[i] * reference[i];
        }
        return energy == 0 ? 0 : dot / Math.Sqrt(energy * referenceEnergy);
    }
}
