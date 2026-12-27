namespace HwSoundMix.TestTone;

public static class TestToneGenerator
{
    public static short[] GeneratePcm16()
    {
        var samples = new short[TestToneConstants.TotalSamples];
        WriteTone(samples.AsSpan(0, TestToneConstants.ToneSamples), TestToneConstants.FirstFrequencyHz);
        // Middle 48,000 samples remain exact 0 (silence).
        WriteTone(
            samples.AsSpan(TestToneConstants.ToneSamples + TestToneConstants.SilenceSamples, TestToneConstants.ToneSamples),
            TestToneConstants.SecondFrequencyHz);
        return samples;
    }

    private static void WriteTone(Span<short> destination, double frequencyHz)
    {
        int length = destination.Length;
        int fade = TestToneConstants.FadeSamples;
        int fadeOutStart = length - fade;
        double phaseStep = 2.0 * Math.PI * frequencyHz / TestToneConstants.DefaultSampleRate;
        double scale = 32767.0 * TestToneConstants.Amplitude;

        for (int n = 0; n < length; n++)
        {
            double env;
            if (n < fade)
            {
                env = 0.5 * (1.0 - Math.Cos(Math.PI * n / fade));
            }
            else if (n >= fadeOutStart)
            {
                int mirror = length - 1 - n;
                env = 0.5 * (1.0 - Math.Cos(Math.PI * mirror / fade));
            }
            else
            {
                env = 1.0;
            }

            double sample = scale * env * Math.Sin(phaseStep * n);
            destination[n] = (short)Math.Round(sample, MidpointRounding.AwayFromZero);
        }
    }
}
