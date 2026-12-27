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

        var gaps = new List<Gap>();
        int expected = Window;
        int unmatched = 0;
        int pos = start + Window;
        while (pos + Window <= recording.Length && expected + Window <= probe.Length + 8)
        {
            var block = recording.Slice(pos, Window);
            // Follow a quiet run past the window boundary before resuming correlation.
            int quiet = block.IndexOfAnyInRange(-0.0001f, 0.0001f);
            if (quiet >= 0)
            {
                int end = pos + quiet;
                while (end < recording.Length && Math.Abs(recording[end]) <= 0.0001f)
                    end++;
                if (end - pos - quiet >= 48)
                {
                    gaps.Add(new(GapKind.Silence, pos + quiet, end - pos - quiet));
                    expected += end - pos;
                    pos = end;
                    continue;
                }
            }

            int found = Locate(block, probe, expected, 2);
            if (found < 0)
                found = Locate(block, probe, expected, Search);
            if (found < 0)
            {
                // A window straddling a jump can contain two different offsets.
                if (++unmatched > 1)
                    return new(start - sentFrame, gaps, false);
                pos += Window;
                expected += Window;
                continue;
            }

            int jump = found - expected;
            if (Math.Abs(jump) > 2)
                gaps.Add(new(jump > 0 ? GapKind.Skip : GapKind.Repeat, pos, Math.Abs(jump)));
            else if (unmatched != 0)
                return new(start - sentFrame, gaps, false);
            unmatched = 0;
            expected = found + Window;
            pos += Window;
        }

        // A partial last window is possible after drift or a non-aligned edit.
        int tail = Math.Min(recording.Length - pos, probe.Length - expected);
        bool complete = unmatched == 0 && expected + tail >= probe.Length - 8;
        if (complete && tail >= 48)
            complete = Correlation(recording.Slice(pos, tail), probe.AsSpan(expected, tail)) >= 0.75;
        return new(start - sentFrame, gaps, complete);
    }

    private static int Locate(ReadOnlySpan<float> block, float[] probe, int expected, int radius)
    {
        int best = -1;
        double score = 0.75;
        for (int i = Math.Max(0, expected - radius); i <= Math.Min(probe.Length - Window, expected + radius); i++)
        {
            double similarity = Correlation(block, probe.AsSpan(i, Window));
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
