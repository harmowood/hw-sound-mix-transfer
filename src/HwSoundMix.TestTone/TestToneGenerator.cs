namespace HwSoundMix.TestTone;

public static class TestToneGenerator
{
    public const int SampleRate = 48_000;
    private const int FadeSamples = 480;

    public static short[] Generate()
    {
        var samples = new short[3 * SampleRate];
        FillTone(samples.AsSpan(0, SampleRate), 440);
        FillTone(samples.AsSpan(2 * SampleRate, SampleRate), 880);
        return samples;
    }

    private static void FillTone(Span<short> samples, int frequency)
    {
        for (int n = 0; n < samples.Length; n++)
        {
            int edge = Math.Min(n, samples.Length - 1 - n);
            double envelope = edge < FadeSamples ? 0.5 * (1 - Math.Cos(Math.PI * edge / FadeSamples)) : 1;
            samples[n] = (short)Math.Round(32767 * 0.1 * envelope * Math.Sin(Math.Tau * frequency * n / SampleRate));
        }
    }
}
