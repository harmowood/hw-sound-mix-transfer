using Microsoft.VisualStudio.TestTools.UnitTesting;

[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace HwSoundMix.TestTone.Tests;

[TestClass]
public sealed class AnalyzerTests
{
    private const int Rate = TestToneGenerator.SampleRate;
    private const int Middle = Rate + Rate / 2;
    private const int TenMs = Rate / 100;

    [TestMethod]
    [DataRow(1, "")]
    [DataRow(2, "")]
    [DataRow(3, "")]
    [DataRow(4, "")]
    [DataRow(5, "")]
    [DataRow(6, "")]
    [DataRow(9, "NO_SIGNAL")]
    [DataRow(10, "NO_SIGNAL")]
    [DataRow(11, "SEGMENTS")]
    [DataRow(12, "SEGMENTS")]
    [DataRow(13, "SEGMENTS")]
    [DataRow(14, "NOISE")]
    [DataRow(15, "NOISE")]
    [DataRow(16, "FREQ")]
    [DataRow(17, "FREQ")]
    [DataRow(18, "FREQ,TONE_LEN,GAP_LEN")]
    [DataRow(19, "GAP_LEN")]
    [DataRow(20, "TONE_LEN")]
    [DataRow(21, "TONE_LEN,DISTORT")]
    [DataRow(22, "TONE_LEN,DISTORT")]
    [DataRow(23, "DISTORT")]
    [DataRow(24, "DISTORT")]
    [DataRow(25, "SEGMENTS")]
    [DataRow(26, "DISTORT")]
    [DataRow(27, "TAIL")]
    public void AnalyzesSpecificationCases(int scenario, string expectedCodes)
    {
        float[] generated = TestToneGenerator.Generate().Select(sample => sample / 32_768f).ToArray();
        float[] recording = Record(generated);
        int afterStop = 6 * Rate;
        float[] input = scenario switch
        {
            1 => generated,
            2 or 18 => recording,
            3 => Scale(recording, -20),
            4 => Record([.. MakeTone(44_100, 440), .. new float[44_100], .. MakeTone(44_100, 880)], 44_100),
            5 => AddNoise(recording, -55),
            6 => Record(generated, lead: (int)(0.51337 * Rate)),
            9 => new float[5 * Rate],
            10 => Scale(recording, -35),
            11 => Record(generated[..Rate]),
            12 => [.. recording, .. recording],
            13 => Replay(recording, afterStop, 4 * Rate - 2 * TenMs, TenMs, 0),
            14 => Replay(recording, afterStop, 4 * Rate - 12 * TenMs, 10 * TenMs, -40),
            15 => AddNoise(recording, -45),
            16 => Record([.. generated[(2 * Rate)..], .. new float[Rate], .. generated[..Rate]]),
            17 => Record([.. MakeTone(Rate, 445), .. generated[Rate..]]),
            19 => Remove(recording, 2 * Rate, TenMs),
            20 => Remove(recording, Middle, Rate / 40),
            21 => Remove(recording, Middle, TenMs),
            22 => [.. recording[..Middle], .. recording[(Middle - TenMs)..]],
            23 => Remove(recording, Middle, 1),
            24 => Mute(recording, Middle, Rate / 1000),
            25 => Mute(recording, Middle, TenMs),
            26 => recording.Select(sample => Math.Clamp(sample * 10.5f, -1f, 1f)).ToArray(),
            27 => Record(generated, tail: 1),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        int sampleRate = scenario is 4 or 18 ? 44_100 : Rate;
        double minTail = scenario is 2 or 27 ? 2.5 : 0;
        ChannelAnalysis actual = ToneAnalyzer.Analyze(input, sampleRate, minTail);
        string[] expected = expectedCodes.Split(',', StringSplitOptions.RemoveEmptyEntries);
        CollectionAssert.AreEquivalent(expected, actual.Codes.ToArray(),
            $"Codes: {string.Join(", ", actual.Codes)}; measurements: {System.Text.Json.JsonSerializer.Serialize(actual)}");

        if (scenario == 1)
        {
            Assert.AreEqual(440, actual.Segments[0].FrequencyHz!.Value, 0.05);
            Assert.AreEqual(880, actual.Segments[1].FrequencyHz!.Value, 0.05);
            Assert.IsTrue(actual.GapMs is >= 1003 and <= 1013);
        }
    }

    [TestMethod]
    public void GeneratesTheSpecifiedPcmSamples()
    {
        short[] samples = TestToneGenerator.Generate();
        Assert.HasCount(144_000, samples);
        for (int n = 0; n < Rate; n++)
        {
            int fadeIndex = n < 480 ? n : n >= 47_520 ? 47_999 - n : 480;
            double gain = 0.5 * (1 - Math.Cos(Math.PI * fadeIndex / 480));
            AssertSample(samples[n], n, gain, 440);
            Assert.AreEqual((short)0, samples[n + Rate]);
            AssertSample(samples[n + 2 * Rate], n, gain, 880);
        }
    }

    private static void AssertSample(short actual, int n, double gain, int frequency)
    {
        double expected = Math.Round(32767 * 0.1 * gain * Math.Sin(2 * Math.PI * frequency * n / 48_000));
        Assert.AreEqual(expected, actual, 1, $"PCM sample {n} at {frequency} Hz");
    }

    private static float[] MakeTone(int rate, int hz)
    {
        var samples = new float[rate];
        for (int i = 0; i < rate; i++)
        {
            double fade = Math.Min(1, Math.Min(i, rate - 1 - i) / (rate / 100.0));
            samples[i] = (float)(0.05 * (1 - Math.Cos(Math.PI * fade)) * Math.Sin(Math.Tau * hz * i / rate));
        }
        return samples;
    }

    private static float[] Record(float[] tone, int rate = Rate, int? lead = null, int tail = 3) =>
        [.. new float[lead ?? rate], .. tone, .. new float[tail * rate]];

    private static float[] Scale(float[] input, double db)
    {
        float gain = (float)Math.Pow(10, db / 20);
        return input.Select(sample => sample * gain).ToArray();
    }

    private static float[] AddNoise(float[] input, double db)
    {
        var random = new Random(42);
        // Uniform noise has RMS of peak / sqrt(3); the sine has RMS of peak / sqrt(2).
        double peak = 0.1 * Math.Sqrt(1.5) * Math.Pow(10, db / 20);
        return input.Select(sample => sample + (float)(peak * (2 * random.NextDouble() - 1))).ToArray();
    }

    private static float[] Replay(float[] input, int destination, int source, int count, double db)
    {
        Scale(input.AsSpan(source, count).ToArray(), db).CopyTo(input, destination);
        return input;
    }

    private static float[] Remove(float[] input, int start, int count) => [.. input[..start], .. input[(start + count)..]];

    private static float[] Mute(float[] input, int start, int count)
    {
        input.AsSpan(start, count).Clear();
        return input;
    }
}
