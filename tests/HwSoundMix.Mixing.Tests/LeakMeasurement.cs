namespace HwSoundMix.Mixing.Tests;

internal sealed record Spectrum(Dictionary<int, double> LevelsDbFs,
    Dictionary<int, double> SeparationDb, double Peak, bool Clipped)
{
    public bool Passed => !Clipped && Peak <= 0.8911 &&
        LevelsDbFs.All(pair => SeparationDb.ContainsKey(pair.Key) || pair.Value >= -50) &&
        SeparationDb.Values.All(db => db >= 60);
}

internal static class LeakMeasurement
{
    public static readonly int[] Frequencies = [500, 700, 1100, 1700];
    public const int Window = MixFormat.SampleRate / 10;

    // Measure each steady window separately so opposite phases cannot cancel across windows.
    public static Spectrum Measure(ReadOnlySpan<float> samples, params int[] expected)
    {
        if (samples.Length != Window || expected.Length == 0 || expected.Except(Frequencies).Any())
            throw new ArgumentException("Expected 100 ms and one or more known tones.");

        double peak = 0;
        foreach (float sample in samples)
            peak = Math.Max(peak, Math.Abs(sample));

        var levels = new Dictionary<int, double>();
        foreach (int hz in Frequencies)
        {
            double sin = 0, cos = 0;
            for (int i = 0; i < Window; i++)
            {
                double phase = Math.Tau * i / Window;
                double weighted = samples[i] * (1 - Math.Cos(phase));
                var (s, c) = Math.SinCos(phase * hz / 10);
                sin += weighted * s;
                cos += weighted * c;
            }
            levels[hz] = 20 * Math.Log10(2 * Math.Sqrt(sin * sin + cos * cos) / Window);
        }

        double weakest = expected.Min(hz => levels[hz]);
        var separation = Frequencies.Except(expected).ToDictionary(hz => hz, hz => weakest - levels[hz]);
        return new(levels, separation, peak, peak >= 32767.0 / 32768);
    }
}
