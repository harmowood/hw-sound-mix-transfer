using HwSoundMix.TestTone;
using HwSoundMix.TestTone.Cli;

[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace HwSoundMix.TestTone.Tests;

[TestClass]
public sealed class TestToneSpecTests
{
    private const int SampleRate48k = 48_000;
    private const int SampleRate44k = 44_100;

    private static double[] GeneratedNormalized()
    {
        short[] pcm = TestToneGenerator.GeneratePcm16();
        var samples = new double[pcm.Length];
        for (int i = 0; i < pcm.Length; i++)
        {
            samples[i] = pcm[i] / 32768.0;
        }

        return samples;
    }

    private static double[] CreateRecording(double preSilenceSec = 1.0, double postSilenceSec = 3.0)
    {
        double[] tone = GeneratedNormalized();
        int pre = (int)Math.Round(preSilenceSec * SampleRate48k);
        int post = (int)Math.Round(postSilenceSec * SampleRate48k);
        var buf = new double[pre + tone.Length + post];
        Array.Copy(tone, 0, buf, pre, tone.Length);
        return buf;
    }

    private static double[] SynthesizeSequence(
        int sampleRate,
        double freq1Hz,
        double freq2Hz,
        double preSec = 1.0,
        double gapSec = 1.0,
        double postSec = 3.0)
    {
        int pre = (int)Math.Round(preSec * sampleRate);
        int toneLen = sampleRate;
        int gap = (int)Math.Round(gapSec * sampleRate);
        int post = (int)Math.Round(postSec * sampleRate);
        int fade = (int)Math.Round(0.010 * sampleRate);

        var buf = new double[pre + toneLen + gap + toneLen + post];
        WriteNormalizedTone(buf.AsSpan(pre, toneLen), sampleRate, freq1Hz, fade);
        WriteNormalizedTone(buf.AsSpan(pre + toneLen + gap, toneLen), sampleRate, freq2Hz, fade);
        return buf;
    }

    private static void WriteNormalizedTone(Span<double> dest, int sampleRate, double freqHz, int fadeSamples)
    {
        int len = dest.Length;
        int fadeOutStart = len - fadeSamples;
        double phaseStep = 2.0 * Math.PI * freqHz / sampleRate;
        for (int n = 0; n < len; n++)
        {
            double env = n < fadeSamples
                ? 0.5 * (1.0 - Math.Cos(Math.PI * n / fadeSamples))
                : n >= fadeOutStart
                    ? 0.5 * (1.0 - Math.Cos(Math.PI * (len - 1 - n) / fadeSamples))
                    : 1.0;
            dest[n] = TestToneConstants.Amplitude * env * Math.Sin(phaseStep * n);
        }
    }

    private static double[] ScaleDb(double[] samples, double deltaDb)
    {
        double gain = Math.Pow(10.0, deltaDb / 20.0);
        var result = new double[samples.Length];
        for (int i = 0; i < samples.Length; i++)
        {
            result[i] = samples[i] * gain;
        }

        return result;
    }

    private static double[] AddWhiteNoiseRelativeToTone(double[] samples, double relativeDb, int seed = 12345)
    {
        // Tone RMS is Amplitude / sqrt(2).
        double toneRms = TestToneConstants.Amplitude / Math.Sqrt(2.0);
        double noiseRms = toneRms * Math.Pow(10.0, relativeDb / 20.0);
        var rng = new Random(seed);
        var result = new double[samples.Length];

        for (int i = 0; i < samples.Length; i++)
        {
            // Box-Muller Gaussian white noise with unit variance.
            double u1 = Math.Max(1e-12, 1.0 - rng.NextDouble());
            double u2 = 1.0 - rng.NextDouble();
            double z = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
            result[i] = Math.Clamp(samples[i] + z * noiseRms, -1.0, 1.0);
        }

        return result;
    }

    private static void AssertCodesExact(ChannelAnalysis channel, params string[] expectedCodes)
    {
        var actual = channel.Codes.OrderBy(c => c, StringComparer.Ordinal).ToArray();
        var expected = expectedCodes.OrderBy(c => c, StringComparer.Ordinal).ToArray();
        CollectionAssert.AreEqual(
            expected,
            actual,
            $"Expected codes [{string.Join(", ", expected)}], actual [{string.Join(", ", actual)}].");
    }

    [TestMethod]
    public void Generator_ProducesExactSpecSamplesAndWavSize()
    {
        short[] samples = TestToneGenerator.GeneratePcm16();
        Assert.HasCount(144_000, samples);

        for (int i = 48_000; i < 96_000; i++)
        {
            Assert.AreEqual((short)0, samples[i], $"Silence sample at index {i} should be exact 0.");
        }

        using var ms = new MemoryStream();
        WavFile.WritePcm16Mono(ms, samples, SampleRate48k);
        Assert.AreEqual(288_044L, ms.Length);
    }

    [TestMethod]
    public void Condition01_GeneratedToneAsIs_PassesWithAccurateFrequency()
    {
        double[] samples = GeneratedNormalized();
        AnalysisResult res = TestToneAnalyzer.Analyze([samples], SampleRate48k);

        Assert.IsTrue(res.Passed);
        AssertCodesExact(res.Channels[0]);
        Assert.HasCount(2, res.Channels[0].Segments);
        Assert.IsLessThanOrEqualTo(0.05, Math.Abs(res.Channels[0].Segments[0].FrequencyHz!.Value - 440.0));
        Assert.IsLessThanOrEqualTo(0.05, Math.Abs(res.Channels[0].Segments[1].FrequencyHz!.Value - 880.0));
    }

    [TestMethod]
    public void Condition02_RecordingWithMinTail2Point5_Passes()
    {
        double[] rec = CreateRecording();
        AnalysisResult res = TestToneAnalyzer.Analyze([rec], SampleRate48k, minTailSec: 2.5);

        Assert.IsTrue(res.Passed);
        AssertCodesExact(res.Channels[0]);
    }

    [TestMethod]
    public void Condition03_RecordingReducedBy20Db_Passes()
    {
        double[] rec = ScaleDb(CreateRecording(), -20.0);
        AnalysisResult res = TestToneAnalyzer.Analyze([rec], SampleRate48k);

        Assert.IsTrue(res.Passed);
        AssertCodesExact(res.Channels[0]);
    }

    [TestMethod]
    public void Condition04_SameToneAt44100Hz_Passes()
    {
        double[] rec = SynthesizeSequence(SampleRate44k, 440.0, 880.0);
        AnalysisResult res = TestToneAnalyzer.Analyze([rec], SampleRate44k);

        Assert.IsTrue(res.Passed);
        AssertCodesExact(res.Channels[0]);
    }

    [TestMethod]
    public void Condition05_RecordingWithMinus55DbWhiteNoise_Passes()
    {
        double[] rec = AddWhiteNoiseRelativeToTone(CreateRecording(), -55.0);
        AnalysisResult res = TestToneAnalyzer.Analyze([rec], SampleRate48k);

        Assert.IsTrue(res.Passed);
        AssertCodesExact(res.Channels[0]);
    }

    [TestMethod]
    public void Condition06_PreSilence0Point51337Sec_Passes()
    {
        double[] rec = CreateRecording(preSilenceSec: 0.51337, postSilenceSec: 3.0);
        AnalysisResult res = TestToneAnalyzer.Analyze([rec], SampleRate48k);

        Assert.IsTrue(res.Passed);
        AssertCodesExact(res.Channels[0]);
    }

    [TestMethod]
    public void Condition07_StereoIdenticalRecording_Passes()
    {
        double[] rec = CreateRecording();
        AnalysisResult res = TestToneAnalyzer.Analyze([rec, (double[])rec.Clone()], SampleRate48k);

        Assert.IsTrue(res.Passed);
        AssertCodesExact(res.Channels[0]);
        AssertCodesExact(res.Channels[1]);
    }

    [TestMethod]
    public void Condition08_RightChannelSilent_RightIsNoSignal()
    {
        double[] rec = CreateRecording();
        var silent = new double[rec.Length];
        AnalysisResult res = TestToneAnalyzer.Analyze([rec, silent], SampleRate48k);

        Assert.IsFalse(res.Passed);
        AssertCodesExact(res.Channels[0]);
        AssertCodesExact(res.Channels[1], FailureCodes.NoSignal);
    }

    [TestMethod]
    public void Condition09_FiveSecondsSilence_NoSignal()
    {
        var silent = new double[5 * SampleRate48k];
        AnalysisResult res = TestToneAnalyzer.Analyze([silent], SampleRate48k);

        Assert.IsFalse(res.Passed);
        AssertCodesExact(res.Channels[0], FailureCodes.NoSignal);
    }

    [TestMethod]
    public void Condition10_RecordingReducedBy35Db_NoSignal()
    {
        double[] rec = ScaleDb(CreateRecording(), -35.0);
        AnalysisResult res = TestToneAnalyzer.Analyze([rec], SampleRate48k);

        Assert.IsFalse(res.Passed);
        AssertCodesExact(res.Channels[0], FailureCodes.NoSignal);
    }

    [TestMethod]
    public void Condition11_Only440Hz_Segments()
    {
        double[] rec = CreateRecording();
        // Zero out 880 Hz tone (starts at 3.0 s = 144,000 samples).
        Array.Clear(rec, 3 * SampleRate48k, SampleRate48k);
        AnalysisResult res = TestToneAnalyzer.Analyze([rec], SampleRate48k);

        Assert.IsFalse(res.Passed);
        AssertCodesExact(res.Channels[0], FailureCodes.Segments);
    }

    [TestMethod]
    public void Condition12_TwoRecordingsConcatenated_Segments()
    {
        double[] rec = CreateRecording();
        var doubled = new double[rec.Length * 2];
        Array.Copy(rec, 0, doubled, 0, rec.Length);
        Array.Copy(rec, 0, doubled, rec.Length, rec.Length);
        AnalysisResult res = TestToneAnalyzer.Analyze([doubled], SampleRate48k);

        Assert.IsFalse(res.Passed);
        AssertCodesExact(res.Channels[0], FailureCodes.Segments);
    }

    [TestMethod]
    public void Condition13_Retransmit10MsNearEndOf880HzAfter2Seconds_Segments()
    {
        double[] rec = CreateRecording();
        int snippetLen = 480; // 10 ms at 48 kHz
        // 880 Hz occupies [3.0s, 4.0s]; take 10 ms just before the 10 ms fade-out.
        int sourceStart = 4 * SampleRate48k - 2 * snippetLen;
        int targetStart = 6 * SampleRate48k; // 2 seconds after 880 Hz ends
        Array.Copy(rec, sourceStart, rec, targetStart, snippetLen);

        AnalysisResult res = TestToneAnalyzer.Analyze([rec], SampleRate48k);

        Assert.IsFalse(res.Passed);
        AssertCodesExact(res.Channels[0], FailureCodes.Segments);
    }

    [TestMethod]
    public void Condition14_Retransmit100MsOf880HzAtMinus40DbAfter2Seconds_Noise()
    {
        double[] rec = CreateRecording();
        int snippetLen = 4_800; // 100 ms at 48 kHz
        int sourceStart = 3 * SampleRate48k + SampleRate48k / 2;
        int targetStart = 6 * SampleRate48k; // 2 seconds after 880 Hz ends
        double gain = Math.Pow(10.0, -40.0 / 20.0);

        for (int i = 0; i < snippetLen; i++)
        {
            rec[targetStart + i] = rec[sourceStart + i] * gain;
        }

        AnalysisResult res = TestToneAnalyzer.Analyze([rec], SampleRate48k);

        Assert.IsFalse(res.Passed);
        AssertCodesExact(res.Channels[0], FailureCodes.Noise);
    }

    [TestMethod]
    public void Condition15_RecordingWithMinus45DbWhiteNoise_Noise()
    {
        double[] rec = AddWhiteNoiseRelativeToTone(CreateRecording(), -45.0);
        AnalysisResult res = TestToneAnalyzer.Analyze([rec], SampleRate48k);

        Assert.IsFalse(res.Passed);
        AssertCodesExact(res.Channels[0], FailureCodes.Noise);
    }

    [TestMethod]
    public void Condition16_Swapped880And440_Freq()
    {
        double[] rec = SynthesizeSequence(SampleRate48k, 880.0, 440.0);
        AnalysisResult res = TestToneAnalyzer.Analyze([rec], SampleRate48k);

        Assert.IsFalse(res.Passed);
        AssertCodesExact(res.Channels[0], FailureCodes.Frequency);
    }

    [TestMethod]
    public void Condition17_440HzChangedTo445Hz_Freq()
    {
        double[] rec = SynthesizeSequence(SampleRate48k, 445.0, 880.0);
        AnalysisResult res = TestToneAnalyzer.Analyze([rec], SampleRate48k);

        Assert.IsFalse(res.Passed);
        AssertCodesExact(res.Channels[0], FailureCodes.Frequency);
    }

    [TestMethod]
    public void Condition18_48kRecordingDeclaredAs44100Hz_FreqToneLenGapLen()
    {
        double[] rec = CreateRecording();
        AnalysisResult res = TestToneAnalyzer.Analyze([rec], SampleRate44k);

        Assert.IsFalse(res.Passed);
        AssertCodesExact(res.Channels[0], FailureCodes.Frequency, FailureCodes.ToneLength, FailureCodes.GapLength);
    }

    [TestMethod]
    public void Condition19_GapSilence0Point99Sec_GapLen()
    {
        double[] rec = SynthesizeSequence(SampleRate48k, 440.0, 880.0, gapSec: 0.99);
        AnalysisResult res = TestToneAnalyzer.Analyze([rec], SampleRate48k);

        Assert.IsFalse(res.Passed);
        AssertCodesExact(res.Channels[0], FailureCodes.GapLength);
    }

    [TestMethod]
    public void Condition20_Remove25MsExact11Cycles_ToneLenOnly()
    {
        double[] rec = CreateRecording();
        int removeLen = 1_200; // 25 ms at 48 kHz = exactly 11 cycles of 440 Hz
        int center = SampleRate48k + SampleRate48k / 2; // middle of 440 Hz tone
        var edited = new double[rec.Length - removeLen];
        Array.Copy(rec, 0, edited, 0, center);
        Array.Copy(rec, center + removeLen, edited, center, rec.Length - (center + removeLen));

        AnalysisResult res = TestToneAnalyzer.Analyze([edited], SampleRate48k);

        Assert.IsFalse(res.Passed);
        AssertCodesExact(res.Channels[0], FailureCodes.ToneLength);
    }

    [TestMethod]
    public void Condition21_Remove10Ms_ToneLenAndDistort()
    {
        double[] rec = CreateRecording();
        int removeLen = 480; // 10 ms at 48 kHz
        int center = SampleRate48k + SampleRate48k / 2;
        var edited = new double[rec.Length - removeLen];
        Array.Copy(rec, 0, edited, 0, center);
        Array.Copy(rec, center + removeLen, edited, center, rec.Length - (center + removeLen));

        AnalysisResult res = TestToneAnalyzer.Analyze([edited], SampleRate48k);

        Assert.IsFalse(res.Passed);
        AssertCodesExact(res.Channels[0], FailureCodes.ToneLength, FailureCodes.Distort);
    }

    [TestMethod]
    public void Condition22_RepeatPreceding10Ms_ToneLenAndDistort()
    {
        double[] rec = CreateRecording();
        int repeatLen = 480; // 10 ms at 48 kHz
        int center = SampleRate48k + SampleRate48k / 2;
        var edited = new double[rec.Length + repeatLen];
        Array.Copy(rec, 0, edited, 0, center);
        Array.Copy(rec, center - repeatLen, edited, center, repeatLen);
        Array.Copy(rec, center, edited, center + repeatLen, rec.Length - center);

        AnalysisResult res = TestToneAnalyzer.Analyze([edited], SampleRate48k);

        Assert.IsFalse(res.Passed);
        AssertCodesExact(res.Channels[0], FailureCodes.ToneLength, FailureCodes.Distort);
    }

    [TestMethod]
    public void Condition23_RemoveSingleSample_Distort()
    {
        double[] rec = CreateRecording();
        int center = SampleRate48k + SampleRate48k / 2;
        var edited = new double[rec.Length - 1];
        Array.Copy(rec, 0, edited, 0, center);
        Array.Copy(rec, center + 1, edited, center, rec.Length - (center + 1));

        AnalysisResult res = TestToneAnalyzer.Analyze([edited], SampleRate48k);

        Assert.IsFalse(res.Passed);
        AssertCodesExact(res.Channels[0], FailureCodes.Distort);
    }

    [TestMethod]
    public void Condition24_ZeroOut1Ms_Distort()
    {
        double[] rec = CreateRecording();
        int center = SampleRate48k + SampleRate48k / 2;
        Array.Clear(rec, center, 48); // 1 ms at 48 kHz

        AnalysisResult res = TestToneAnalyzer.Analyze([rec], SampleRate48k);

        Assert.IsFalse(res.Passed);
        AssertCodesExact(res.Channels[0], FailureCodes.Distort);
    }

    [TestMethod]
    public void Condition25_ZeroOut10Ms_Segments()
    {
        double[] rec = CreateRecording();
        int center = SampleRate48k + SampleRate48k / 2;
        Array.Clear(rec, center, 480); // 10 ms at 48 kHz

        AnalysisResult res = TestToneAnalyzer.Analyze([rec], SampleRate48k);

        Assert.IsFalse(res.Passed);
        AssertCodesExact(res.Channels[0], FailureCodes.Segments);
    }

    [TestMethod]
    public void Condition26_ClippedAt10Point5x_Distort()
    {
        double[] rec = CreateRecording();
        for (int i = 0; i < rec.Length; i++)
        {
            rec[i] = Math.Clamp(rec[i] * 10.5, -1.0, 1.0);
        }

        AnalysisResult res = TestToneAnalyzer.Analyze([rec], SampleRate48k);

        Assert.IsFalse(res.Passed);
        AssertCodesExact(res.Channels[0], FailureCodes.Distort);
    }

    [TestMethod]
    public void Condition27_PostSilence1SecWithMinTail2Point5_Tail()
    {
        double[] rec = CreateRecording(preSilenceSec: 1.0, postSilenceSec: 1.0);
        AnalysisResult res = TestToneAnalyzer.Analyze([rec], SampleRate48k, minTailSec: 2.5);

        Assert.IsFalse(res.Passed);
        AssertCodesExact(res.Channels[0], FailureCodes.Tail);
    }
}
