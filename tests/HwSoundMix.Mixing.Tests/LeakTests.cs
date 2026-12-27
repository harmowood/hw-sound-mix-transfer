using HwSoundMix.TestTone.Cli;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static HwSoundMix.Mixing.Tests.LeakMeasurement;

namespace HwSoundMix.Mixing.Tests;

[TestClass]
public sealed class LeakTests
{
    private const int Block = MixFormat.BlockFrames;
    private static readonly int[][] Routes = [[700, 1100], [500, 1100], [500, 700, 1100]];

    [TestMethod]
    public void RoutesRemainIsolatedAcrossChangesAndUnderrun()
    {
        var tracks = RenderRoutes(1);
        var reference = RenderRoutes(0);
        CheckLevels(tracks);
        for (int o = 0; o < 3; o++)
            CollectionAssert.AreEqual(reference[o], tracks[o]);
    }

    private const int PhaseBlocks = 25;

    private static float[][] RenderRoutes(float fourthGain)
    {
        var mixer = new Mixer(4, 3);
        var settings = new MixSettings(4, 3);
        for (int output = 0; output < 3; output++)
            for (int source = 0; source < 4; source++)
                settings = settings.With(source, output, new(Routes[output].Contains(Frequencies[source]), 1, false));

        var queues = Frequencies.Select(_ => new AudioQueue()).ToArray();
        var sessions = queues.Select(q => q.Start()).ToArray();
        var input = new float[4 * Block];
        var outputBlock = new float[3 * Block];
        var tracks = Routes.Select(_ => new float[5 * PhaseBlocks * Block]).ToArray();
        for (int b = 0; b < 5 * PhaseBlocks; b++)
        {
            int phase = b / PhaseBlocks;
            if (b % PhaseBlocks == 0)
            {
                for (int o = 0; o < 3; o++)
                    settings = settings.With(2, o, new(true, phase == 2 ? 0.5f : 1, phase == 1));
                mixer.Apply(settings);
            }
            for (int s = 0; s < 4; s++)
            {
                var block = input.AsSpan(s * Block, Block);
                for (int i = 0; i < Block; i++)
                    block[i] = Tone(Frequencies[s], i) * (s == 3 ? fourthGain : phase == 3 ? 1 : 0.1f);
                if (s == 3 || b < 4 * PhaseBlocks || b >= 4 * PhaseBlocks + 2)
                    queues[s].Write(sessions[s], block);
                queues[s].Read(block);
            }
            mixer.Process(input, outputBlock);
            for (int o = 0; o < 3; o++)
                outputBlock.AsSpan(o * Block, Block).CopyTo(tracks[o].AsSpan(b * Block));
        }

        return tracks.Select(RoundTrip).ToArray();
    }

    private static void CheckLevels(float[][] tracks)
    {
        for (int o = 0; o < 3; o++)
        {
            float[] wav = tracks[o];
            Assert.IsTrue(wav.All(sample => Math.Abs(sample) <= 0.8911));
            Assert.IsTrue(wav.AsSpan(102 * Block, 2 * Block).IndexOfAnyExcept(0f) < 0);
            for (int phase = 0; phase < 5; phase++)
            {
                int[] expected = phase == 1 ? Routes[o][..^1] : Routes[o];
                for (int offset = 5; offset < PhaseBlocks; offset += 10)
                {
                    var result = Measure(wav.AsSpan((phase * PhaseBlocks + offset) * Block, Window), expected);
                    Console.WriteLine($"{o}/{phase}/{offset} peak={result.Peak:F6} " +
                        string.Join(" ", Frequencies.Select(hz => $"{result.LevelsDbFs[hz]:F2}")) +
                        $" min={result.SeparationDb.Values.Min():F2}");
                    Assert.IsTrue(result.Passed);
                    if (phase == 2)
                        Assert.AreEqual(-26.02, result.LevelsDbFs[1100], 0.01);
                    if (phase == 3)
                        Assert.AreEqual(0.891, result.Peak, 0.0001);
                }
            }
        }
    }

    [TestMethod]
    public void ProbeMeasuresQueueAndMixerDelay()
    {
        var queue = new AudioQueue();
        int session = queue.Start();
        var mixer = new Mixer(1, 1);
        mixer.Apply(new MixSettings(1, 1).With(0, 0, new(true, 1, false)));
        var probe = TimingMeasurement.Probe();
        var track = new float[probe.Length + 2 * Block];
        var block = new float[Block];
        for (int i = 0; i < track.Length; i += Block)
        {
            if (i < probe.Length)
                queue.Write(session, probe.AsSpan(i, Block));
            queue.Read(block);
            mixer.Process(block, track.AsSpan(i, Block));
        }
        var timing = TimingMeasurement.Measure(RoundTrip(track), 0);
        Assert.AreEqual(960, timing.DelayFrames);
        Assert.IsTrue(timing.Passed);
    }

    [TestMethod]
    [DataRow(59.9, false)]
    [DataRow(60.1, true)]
    public void LeakBoundaryUsesWeakestWantedTone(double separation, bool pass)
    {
        var samples = new float[Window];
        for (int i = 0; i < samples.Length; i++)
            samples[i] = 0.3f * Tone(700, i) + 0.1f * Tone(1100, i) +
                (float)(0.1 * Math.Pow(10, -separation / 20)) * Tone(1700, i);
        var result = Measure(samples, 700, 1100);
        Assert.AreEqual(separation, result.SeparationDb[1700], 0.01);
        Assert.AreEqual(pass, result.Passed);
    }

    [TestMethod]
    public void UnknownPhaseGainAndClockSkewStillRequireAllWantedTones()
    {
        var samples = new float[Window];
        for (int i = 0; i < samples.Length; i++)
            samples[i] = 0.02f * Tone(500, (i + 137) * 1.0001);
        Assert.IsTrue(Measure(samples, 500).Passed);
        Assert.IsFalse(Measure(samples, 500, 700).Passed);
        samples[351] = -1.2f;
        var clipped = Measure(RoundTrip(samples), 500);
        Assert.IsTrue(clipped.Clipped);
        Assert.IsFalse(clipped.Passed);
    }

    [TestMethod]
    public void ProbeTracksClockDriftAndRejectsExcessDelay()
    {
        var probe = TimingMeasurement.Probe();
        var recording = new float[probe.Length + 1711];
        for (int i = 0; i < probe.Length; i++)
            recording[i + 1711] = 0.1f * probe[(int)Math.Round(i * 0.9999)];
        var result = TimingMeasurement.Measure(recording, 271);
        Assert.AreEqual(1440, result.DelayFrames);
        Assert.IsTrue(result.Passed);
        Assert.IsFalse(TimingMeasurement.Measure(recording, 270).Passed);
        Assert.IsFalse(TimingMeasurement.Measure(recording.AsSpan(0, 30000), 271).Passed);
    }

    [TestMethod]
    [DataRow("Silence", 24000)]
    [DataRow("Skip", 24000)]
    [DataRow("Repeat", 24000)]
    [DataRow("Silence", 24117)]
    [DataRow("Skip", 24117)]
    [DataRow("Repeat", 24117)]
    public void ProbeIdentifiesDiscontinuity(string name, int at)
    {
        var kind = Enum.Parse<GapKind>(name);
        var probe = TimingMeasurement.Probe();
        float[] edited = kind switch
        {
            GapKind.Skip => [.. probe[..at], .. probe[(at + Block)..]],
            GapKind.Repeat => [.. probe[..at], .. probe[(at - Block)..]],
            _ => [.. probe[..at], .. new float[Block], .. probe[(at + Block)..]]
        };
        var timing = TimingMeasurement.Measure(RoundTrip(edited), 0);
        Assert.IsFalse(timing.Passed);
        var gap = timing.Gaps.Single();
        Assert.AreEqual(kind, gap.Kind);
        Assert.AreEqual(Block, gap.Frames);
        Assert.IsTrue(Math.Abs(gap.RecordingFrame - at) < 240);
    }

    [TestMethod]
    public void QuietRunsAfterZeroCrossingsAreMeasuredThroughNoise()
    {
        foreach (int length in new[] { 48, 96, 240, 480, 960 })
        {
            var recording = Interpolate(0, 0.5, 1, 0.0002f);
            const int at = 1000 + 24117;
            for (int i = at; i < at + length; i++)
                recording[i] = i % 2 == 0 ? 0.0002f : -0.0002f;
            var timing = TimingMeasurement.Measure(recording, 1000);
            Assert.IsFalse(timing.Passed);
            var gap = timing.Gaps.Single();
            Assert.AreEqual(GapKind.Silence, gap.Kind);
            Assert.IsTrue(Math.Abs(gap.RecordingFrame - at) <= 1);
            Assert.IsTrue(Math.Abs(gap.Frames - length) <= 2);
        }
    }

    [TestMethod]
    [DataRow(-200)]
    [DataRow(-100)]
    [DataRow(-50)]
    [DataRow(0)]
    [DataRow(50)]
    [DataRow(100)]
    [DataRow(200)]
    public void ClockSkewWithFractionalDelayAndTrailingSilence(int ppm)
    {
        foreach (double fraction in new[] { 0, 0.25, 0.5 })
        {
            var recording = Interpolate(ppm, fraction, 0.1, 0.0005f);
            Assert.IsTrue(TimingMeasurement.Measure(recording, 1000).Passed, $"fraction={fraction}");
            Assert.IsFalse(TimingMeasurement.Measure(recording.AsSpan(0, 49000 - 48), 1000).Passed);
        }
    }

    private static float[] Interpolate(int ppm, double fraction, double gain, float noise)
    {
        var probe = TimingMeasurement.Probe();
        var random = new Random(3);
        var recording = new float[1000 + probe.Length + Block];
        for (int i = 0; i < recording.Length; i++)
        {
            double x = (i - 1000) * (1 + ppm * 1e-6) + fraction;
            int k = (int)Math.Floor(x);
            double f = x - k;
            double a = (uint)k < probe.Length ? probe[k] : 0;
            double b = (uint)(k + 1) < probe.Length ? probe[k + 1] : 0;
            recording[i] = (float)(gain * (a * (1 - f) + b * f) + noise * (2 * random.NextDouble() - 1));
        }
        return recording;
    }

    private static float Tone(int hz, double frame) =>
        (float)Math.Cos(Math.Tau * hz * frame / MixFormat.SampleRate);

    private static float[] RoundTrip(float[] samples)
    {
        var pcm = new short[samples.Length];
        SampleConverter.ToInt16(samples, pcm);
        var temp = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "temp"));
        string path = Path.Combine(temp.FullName, $"{Guid.NewGuid()}.wav");
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.None, 4096, FileOptions.DeleteOnClose);
        WaveFile.Write(file, pcm);
        file.Position = 0;
        var wav = WaveFile.Read(file);
        Assert.AreEqual(MixFormat.SampleRate, wav.SampleRate);
        return wav.Channels.Single();
    }
}
