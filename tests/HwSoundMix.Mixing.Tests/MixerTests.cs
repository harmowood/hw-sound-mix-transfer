using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.Mixing.Tests;

[TestClass]
public sealed class MixerTests
{
    private const int Block = MixFormat.BlockFrames;
    private static readonly float[] Frequencies = [500f, 700f, 1_100f, 1_700f];

    [TestMethod]
    public void C01_InitialStateOutputsAllZeros()
    {
        var mixer = new Mixer(4, 3);
        var inputs = new float[4 * Block];
        var outputs = new float[3 * Block];

        for (int b = 0; b < 5; b++)
        {
            FillSineInputs(inputs, b, [0.5f, 0.5f, 0.5f, 0.5f]);
            Array.Fill(outputs, 99f);
            mixer.Process(inputs, outputs);

            foreach (float sample in outputs)
                Assert.AreEqual(0f, sample);
        }

        for (int o = 0; o < 3; o++)
            Assert.AreEqual(new OutputStats(1f, 0), mixer.GetStats(o));
    }

    [TestMethod]
    public void C02_PerOutputRoutingMatchesDelayedSumWithinTolerance()
    {
        var mixer = new Mixer(4, 3);
        mixer.Apply(CreateStandardMix());

        var inputs = new float[4 * Block];
        var prevInputs = new float[4 * Block];
        var outputs = new float[3 * Block];
        float[] amps = [0.25f, 0.25f, 0.25f, 0.25f];

        for (int b = 0; b < 20; b++)
        {
            FillSineInputs(inputs, b, amps);
            mixer.Process(inputs, outputs);

            if (b == 0)
            {
                foreach (float sample in outputs)
                    Assert.AreEqual(0f, sample);
            }
            else if (b >= 2)
            {
                for (int n = 0; n < Block; n++)
                {
                    float a = prevInputs[0 * Block + n];
                    float bTone = prevInputs[1 * Block + n];
                    float self = prevInputs[2 * Block + n];

                    Assert.AreEqual(bTone + self, outputs[0 * Block + n], 1e-6f);
                    Assert.AreEqual(a + self, outputs[1 * Block + n], 1e-6f);
                    Assert.AreEqual(a + bTone + self, outputs[2 * Block + n], 1e-6f);
                }
            }

            inputs.CopyTo(prevInputs, 0);
        }
    }

    [TestMethod]
    public void C03_DisabledSelfAndMutedRoutesAreBitIdenticalToSilence()
    {
        // Route 3 -> output 2 is enabled but muted; route 3 -> output 0/1 is disabled; route 0 -> output 0 is disabled.
        var settings = CreateStandardMix()
            .With(3, 2, new Route(true, 2f, true));

        float[] silentRun = RunMixBlocks(settings, [0f, 0.25f, 0.25f, 0f], 6);
        float[] loudRun = RunMixBlocks(settings, [1f, 0.25f, 0.25f, 1f], 6);

        // Output 0 (for A): neither source 0 (A) nor source 3 (4th) is active -> bit-identical.
        AssertBitEqualSlice(silentRun, loudRun, 0, 3, 6);

        // Compare source 3 only across all 3 outputs (including muted route 3 -> 2).
        float[] silent4th = RunMixBlocks(settings, [0.25f, 0.25f, 0.25f, 0f], 6);
        float[] loud4th = RunMixBlocks(settings, [0.25f, 0.25f, 0.25f, 1f], 6);
        AssertBitEqual(silent4th, loud4th);
    }

    [TestMethod]
    public void C04_NonFiniteOnDisabledOrMutedRoutesMatchesSilentBitForBit()
    {
        var settings = CreateStandardMix()
            .With(3, 2, new Route(true, 1f, true));

        float[] baseline = RunMixBlocks(settings, [0.25f, 0.25f, 0.25f, 0f], 6);

        var mixer = new Mixer(4, 3);
        mixer.Apply(settings);
        var inputs = new float[4 * Block];
        var outputs = new float[3 * Block];
        var actual = new float[6 * 3 * Block];

        for (int b = 0; b < 6; b++)
        {
            FillSineInputs(inputs, b, [0.25f, 0.25f, 0.25f, 0f]);
            for (int n = 0; n < Block; n++)
            {
                inputs[3 * Block + n] = (n % 3) switch
                {
                    0 => float.NaN,
                    1 => float.PositiveInfinity,
                    _ => float.NegativeInfinity
                };
            }

            mixer.Process(inputs, outputs);
            outputs.CopyTo(actual, b * 3 * Block);
        }

        foreach (float sample in actual)
            Assert.IsTrue(float.IsFinite(sample));
        AssertBitEqual(baseline, actual);
    }

    [TestMethod]
    public void C05_ActiveRouteSanitizesNonFiniteAndClampsHugeFiniteValues()
    {
        // Part A: NaN and Inf on active route are treated as 0.
        var mixerA = new Mixer(1, 1);
        mixerA.Apply(new MixSettings(1, 1).With(0, 0, new Route(true, 1f, false)));
        var inA = new float[Block];
        var outA = new float[Block];

        Array.Fill(inA, 0.2f);
        mixerA.Process(inA, outA); // ramp up
        inA[10] = float.NaN;
        inA[11] = float.PositiveInfinity;
        inA[12] = float.NegativeInfinity;
        mixerA.Process(inA, outA); // block with non-finite stored
        Array.Fill(inA, 0.2f);
        mixerA.Process(inA, outA); // outputs block with non-finite

        Assert.AreEqual(0f, outA[10]);
        Assert.AreEqual(0f, outA[11]);
        Assert.AreEqual(0f, outA[12]);
        Assert.AreEqual(0.2f, outA[13], 1e-6f);

        // Part B: Huge finite values are clamped to +-8 before gain, output stays finite <= 0.891, and recovers within 2s.
        var mixerB = new Mixer(16, 1);
        var settingsB = new MixSettings(16, 1);
        for (int s = 0; s < 16; s++)
            settingsB = settingsB.With(s, 0, new Route(true, 2f, false));
        mixerB.Apply(settingsB);

        var inB = new float[16 * Block];
        var outB = new float[Block];
        Array.Fill(inB, 0.01f);
        mixerB.Process(inB, outB); // ramp up

        for (int i = 0; i < inB.Length; i++)
        {
            inB[i] = (i % 5) switch
            {
                0 => float.NaN,
                1 => float.PositiveInfinity,
                2 => float.NegativeInfinity,
                3 => float.MaxValue,
                _ => float.MinValue
            };
        }

        for (int b = 0; b < 3; b++)
        {
            mixerB.Process(inB, outB);
            foreach (float sample in outB)
            {
                Assert.IsTrue(float.IsFinite(sample));
                Assert.IsLessThanOrEqualTo(0.891f, MathF.Abs(sample));
            }
        }

        // Verify +-8 clamping numerically on a single source (peak = 8 -> r = 0.891 / 8).
        var single = new Mixer(1, 1);
        single.Apply(new MixSettings(1, 1).With(0, 0, new Route(true, 1f, false)));
        var sIn = new float[Block];
        var sOut = new float[Block];
        Array.Fill(sIn, 0.1f);
        single.Process(sIn, sOut); // ramp up
        Array.Fill(sIn, float.MaxValue);
        sIn[0] = float.MinValue;
        single.Process(sIn, sOut);
        Assert.AreEqual(0.891f / 8f, single.GetStats(0).Reduction, 1e-6f);
        single.Process(sIn, sOut);
        Assert.AreEqual(-0.891f, sOut[0], 1e-5f);
        Assert.AreEqual(0.891f, sOut[1], 1e-5f);

        // Return worst-case 16-source mixer to quiet signal -> recovers to Reduction == 1 within 2 seconds (200 blocks).
        Array.Fill(inB, 0.01f);
        for (int b = 0; b < 200; b++)
        {
            mixerB.Process(inB, outB);
            foreach (float sample in outB)
            {
                Assert.IsTrue(float.IsFinite(sample));
                Assert.IsLessThanOrEqualTo(0.891f, MathF.Abs(sample));
            }
        }

        Assert.AreEqual(1f, mixerB.GetStats(0).Reduction);
    }

    [TestMethod]
    public void C06_MuteUnmuteAndGainChangesRampSmoothlyInOneBlock()
    {
        var mixer = new Mixer(1, 1);
        var inputs = new float[Block];
        var outputs = new float[Block];
        Array.Fill(inputs, 0.25f); // stays below 0.891 even at gain 2.0 (0.5 <= 0.891)

        // Start at gain 1.0 and settle.
        mixer.Apply(new MixSettings(1, 1).With(0, 0, new Route(true, 1f, false)));
        mixer.Process(inputs, outputs); // ramp 0 -> 1 stored
        mixer.Process(inputs, outputs); // outputs ramp 0 -> 1, steady 1 stored
        VerifyRamp(outputs, 0.25f, 0f, 1f);

        mixer.Process(inputs, outputs); // outputs steady 1
        foreach (float sample in outputs)
            Assert.AreEqual(0.25f, sample, 1e-6f);

        // Gain change 1.0 -> 2.0
        mixer.Apply(new MixSettings(1, 1).With(0, 0, new Route(true, 2f, false)));
        mixer.Process(inputs, outputs); // ramp 1 -> 2 stored
        mixer.Process(inputs, outputs); // outputs ramp 1 -> 2
        VerifyRamp(outputs, 0.25f, 1f, 2f);
        mixer.Process(inputs, outputs); // outputs steady 2
        foreach (float sample in outputs)
            Assert.AreEqual(0.5f, sample, 1e-6f);

        // Mute (2.0 -> 0.0)
        mixer.Apply(new MixSettings(1, 1).With(0, 0, new Route(true, 2f, true)));
        mixer.Process(inputs, outputs); // 0..10 ms: previous steady block, fade-out stored
        mixer.Process(inputs, outputs); // 10..20 ms: outputs fade-out 2 -> 0
        VerifyRamp(outputs, 0.25f, 2f, 0f);
        Assert.AreEqual(0f, outputs[Block - 1]); // exact 0 on sample 479

        mixer.Process(inputs, outputs); // 20..30 ms: completely 0
        foreach (float sample in outputs)
            Assert.AreEqual(0, BitConverter.SingleToInt32Bits(sample));

        // Unmute (0.0 -> 2.0)
        mixer.Apply(new MixSettings(1, 1).With(0, 0, new Route(true, 2f, false)));
        mixer.Process(inputs, outputs); // ramp 0 -> 2 stored
        mixer.Process(inputs, outputs); // outputs ramp 0 -> 2
        VerifyRamp(outputs, 0.25f, 0f, 2f);
    }

    [TestMethod]
    public void C07_SimultaneousPeaksAndSuddenJumpStayUnderLimitAndRecover()
    {
        var mixer = new Mixer(3, 1);
        var settings = new MixSettings(3, 1)
            .With(0, 0, new Route(true, 2f, false))
            .With(1, 0, new Route(true, 2f, false))
            .With(2, 0, new Route(true, 2f, false));
        mixer.Apply(settings);

        var inputs = new float[3 * Block];
        var outputs = new float[Block];

        // Settle at silence first so gain is already 2.0 before a sudden jump to max.
        mixer.Process(inputs, outputs);
        mixer.Process(inputs, outputs);

        // Sudden jump: 3 identical in-phase 500 Hz full-scale waves at gain 2 (peak sum = 6.0).
        for (int b = 0; b < 10; b++)
        {
            for (int n = 0; n < Block; n++)
            {
                float wave = MathF.Sin(2f * MathF.PI * 500f * (b * Block + n) / MixFormat.SampleRate);
                inputs[0 * Block + n] = wave;
                inputs[1 * Block + n] = wave;
                inputs[2 * Block + n] = wave;
            }

            mixer.Process(inputs, outputs);
            foreach (float sample in outputs)
                Assert.IsLessThanOrEqualTo(0.891f, MathF.Abs(sample));
        }

        Assert.IsLessThan(0.2f, mixer.GetStats(0).Reduction);
        Assert.AreEqual(0L, mixer.GetStats(0).ClippedFrames);

        // Drop signal to small amplitude (sum = 0.3 <= 0.891) and verify recovery within 1s (100 blocks).
        Array.Fill(inputs, 0.05f);
        for (int b = 0; b < 100; b++)
        {
            mixer.Process(inputs, outputs);
            foreach (float sample in outputs)
                Assert.IsLessThanOrEqualTo(0.891f, MathF.Abs(sample));
        }

        Assert.AreEqual(1f, mixer.GetStats(0).Reduction);
        mixer.Process(inputs, outputs);
        foreach (float sample in outputs)
            Assert.AreEqual(0.3f, sample, 1e-6f);
    }

    [TestMethod]
    public void C08_AutoReduceOffAndRuntimeTogglePreserveDelayAndClipStats()
    {
        var mixer = new Mixer(3, 1);
        var baseSettings = new MixSettings(3, 1)
            .With(0, 0, new Route(true, 2f, false))
            .With(1, 0, new Route(true, 2f, false))
            .With(2, 0, new Route(true, 2f, false));
        mixer.Apply(baseSettings.WithAutoReduce(false));

        var inputs = new float[3 * Block];
        var outputs = new float[Block];

        // Settle gain at 2.0 with silence.
        mixer.Process(inputs, outputs);
        mixer.Process(inputs, outputs);

        // Feed known block where exactly 120 samples exceed |sum| > 1.0 (sum = 6.0) and 360 are 0.3.
        Array.Fill(inputs, 0.05f); // sum = 0.3
        for (int n = 0; n < 120; n++)
        {
            inputs[0 * Block + n] = 1f;
            inputs[1 * Block + n] = 1f;
            inputs[2 * Block + n] = 1f;
        }

        mixer.Process(inputs, outputs); // held
        mixer.Process(inputs, outputs); // outputs clipped block

        Assert.AreEqual(1f, mixer.GetStats(0).Reduction);
        Assert.AreEqual(120L, mixer.GetStats(0).ClippedFrames);
        for (int n = 0; n < 120; n++)
            Assert.AreEqual(1f, outputs[n]);
        for (int n = 120; n < Block; n++)
            Assert.AreEqual(0.3f, outputs[n], 1e-6f);

        // Toggle OFF -> ON while loud signal continues.
        mixer.Apply(baseSettings.WithAutoReduce(true));
        mixer.Process(inputs, outputs); // transition block (clamped to +-0.891)
        foreach (float sample in outputs)
            Assert.IsLessThanOrEqualTo(0.891f, MathF.Abs(sample));

        long clippedAfterTransition = mixer.GetStats(0).ClippedFrames;
        // Next block after turning ON: must not exceed 0.891 and must not clip further.
        mixer.Process(inputs, outputs);
        foreach (float sample in outputs)
            Assert.IsLessThanOrEqualTo(0.891f, MathF.Abs(sample));
        Assert.AreEqual(clippedAfterTransition, mixer.GetStats(0).ClippedFrames);
        Assert.IsLessThan(0.2f, mixer.GetStats(0).Reduction);

        // Toggle ON -> OFF: reduction smoothly returns to 1.0 and delay stays 10 ms (1 block).
        mixer.Apply(baseSettings.WithAutoReduce(false));
        Array.Fill(inputs, 0.05f); // quiet sum = 0.3
        for (int b = 0; b < 50; b++)
            mixer.Process(inputs, outputs);
        Assert.AreEqual(1f, mixer.GetStats(0).Reduction);

        // Verify delay is still exactly 1 block (10 ms) across toggles using an impulse marker.
        Array.Clear(inputs);
        inputs[0] = 0.1f; // sum at n=0 is 0.2
        mixer.Process(inputs, outputs); // outputs previous quiet block, stores marker
        Assert.AreEqual(0.3f, outputs[0], 1e-6f);

        Array.Clear(inputs);
        mixer.Apply(baseSettings.WithAutoReduce(true));
        mixer.Process(inputs, outputs); // outputs marker block (exactly 1 block later)
        Assert.AreEqual(0.2f, outputs[0], 1e-6f);
        Assert.AreEqual(0f, outputs[1]);
    }

    [TestMethod]
    public void C12_ResetClearsHeldAudioResetsStatsAndRampsFromZero()
    {
        var mixer = new Mixer(1, 1);
        var settings = new MixSettings(1, 1).With(0, 0, new Route(true, 2f, false));
        mixer.Apply(settings.WithAutoReduce(false));

        var inputs = new float[Block];
        var outputs = new float[Block];

        // Produce clipping first so ClippedFrames > 0.
        Array.Fill(inputs, 1f);
        mixer.Process(inputs, outputs);
        mixer.Process(inputs, outputs);
        Assert.IsGreaterThan(0L, mixer.GetStats(0).ClippedFrames);

        // Switch AutoReduce ON so Reduction < 1.
        mixer.Apply(settings.WithAutoReduce(true));
        mixer.Process(inputs, outputs);
        mixer.Process(inputs, outputs);
        Assert.IsLessThan(1f, mixer.GetStats(0).Reduction);

        // Reset mid-limiting and feed silence: no old audio comes out, stats reset to (1, 0).
        mixer.Reset();
        Assert.AreEqual(new OutputStats(1f, 0), mixer.GetStats(0));

        Array.Clear(inputs);
        for (int b = 0; b < 2; b++)
        {
            mixer.Process(inputs, outputs);
            foreach (float sample in outputs)
                Assert.AreEqual(0f, sample);
        }

        // Trigger limiting again, then Reset and feed constant 0.2f directly:
        // block 0 outputs 0 (no old audio), block 1 ramps 0 -> 2 over 1 block, block 2 is steady 0.4f.
        Array.Fill(inputs, 1f);
        mixer.Process(inputs, outputs);
        mixer.Process(inputs, outputs);
        Assert.IsLessThan(1f, mixer.GetStats(0).Reduction);

        mixer.Reset();
        Assert.AreEqual(new OutputStats(1f, 0), mixer.GetStats(0));

        Array.Fill(inputs, 0.2f);
        mixer.Process(inputs, outputs); // held silence out, ramp 0 -> 2 stored
        foreach (float sample in outputs)
            Assert.AreEqual(0f, sample);

        mixer.Process(inputs, outputs); // outputs ramp 0 -> 2
        VerifyRamp(outputs, 0.2f, 0f, 2f);

        mixer.Process(inputs, outputs); // steady 0.4f
        foreach (float sample in outputs)
            Assert.AreEqual(0.4f, sample, 1e-6f);
        Assert.AreEqual(1f, mixer.GetStats(0).Reduction);
    }

    [TestMethod]
    public void C13_ConcurrentSettingsSwitchingDoesNotMixWithinBlock()
    {
        var mixer = new Mixer(2, 1);
        var onlyA = new MixSettings(2, 1).With(0, 0, new Route(true, 1f, false));
        var onlyB = new MixSettings(2, 1).With(1, 0, new Route(true, 1f, false));
        mixer.Apply(onlyA);

        var inputs = new float[2 * Block];
        Array.Fill(inputs, 0.2f, 0, Block);     // source 0 = +0.2
        Array.Fill(inputs, -0.2f, Block, Block); // source 1 = -0.2
        var outputs = new float[Block];

        using var stop = new CancellationTokenSource();
        Task writer = Task.Run(() =>
        {
            bool toggle = false;
            while (!stop.IsCancellationRequested)
            {
                mixer.Apply(toggle ? onlyA : onlyB);
                _ = mixer.GetStats(0);
                toggle = !toggle;
            }
        });

        try
        {
            // For each block, route gains change linearly over the full 480 samples (or stay flat).
            // Therefore, consecutive output differences within a single block must be constant!
            for (int b = 0; b < 1_000; b++)
            {
                mixer.Process(inputs, outputs);
                float expectedSlope = outputs[1] - outputs[0];
                for (int n = 1; n < Block - 1; n++)
                {
                    float slope = outputs[n + 1] - outputs[n];
                    Assert.AreEqual(expectedSlope, slope, 1e-5f,
                        $"Settings changed mid-block at block {b}, sample {n}.");
                }
            }
        }
        finally
        {
            stop.Cancel();
            writer.Wait();
        }
    }

    [TestMethod]
    public void C14_MixerProcessAllocatesZeroBytesAfterWarmup()
    {
        var mixer = new Mixer(4, 3);
        mixer.Apply(CreateStandardMix());
        var inputs = new float[4 * Block];
        var outputs = new float[3 * Block];
        FillSineInputs(inputs, 0, [0.25f, 0.25f, 0.25f, 0.25f]);

        // Warmup
        for (int i = 0; i < 10; i++)
            mixer.Process(inputs, outputs);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1_000; i++)
            mixer.Process(inputs, outputs);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.AreEqual(0L, allocated);
    }

    [TestMethod]
    public void C17_MixerAndSettingsExceptionsDoNotMutateStateOrOutput()
    {
        // MixSettings constructor bounds
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new MixSettings(0, 1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new MixSettings(-1, 1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new MixSettings(MixFormat.MaxSources + 1, 1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new MixSettings(1, 0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new MixSettings(1, -1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new MixSettings(1, MixFormat.MaxOutputs + 1));

        // Mixer constructor bounds
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new Mixer(0, 1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new Mixer(1, MixFormat.MaxOutputs + 1));

        var settings = new MixSettings(2, 2);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _ = settings[-1, 0]);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _ = settings[2, 0]);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _ = settings[0, -1]);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _ = settings[0, 2]);

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => settings.With(-1, 0, new Route(true, 1f, false)));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => settings.With(0, 2, new Route(true, 1f, false)));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => settings.With(0, 0, new Route(true, -0.01f, false)));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => settings.With(0, 0, new Route(true, 2.01f, false)));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => settings.With(0, 0, new Route(true, float.NaN, false)));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => settings.With(0, 0, new Route(true, float.PositiveInfinity, false)));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => settings.With(0, 0, new Route(true, float.NegativeInfinity, false)));
        Assert.AreEqual(new Route(false, 1f, false), settings[0, 0]);

        var mixer = new Mixer(2, 2);
        var valid = settings.With(0, 0, new Route(true, 1f, false));
        mixer.Apply(valid);

        // Apply null & dimension mismatch must leave current settings intact.
        Assert.ThrowsExactly<ArgumentNullException>(() => mixer.Apply(null!));
        Assert.ThrowsExactly<ArgumentException>(() => mixer.Apply(new MixSettings(1, 2)));
        Assert.ThrowsExactly<ArgumentException>(() => mixer.Apply(new MixSettings(2, 1)));

        // GetStats bounds
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => mixer.GetStats(-1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => mixer.GetStats(2));

        // Process wrong lengths must not mutate outputs or mixer state.
        var badIn = new float[Block];
        var goodIn = new float[2 * Block];
        var badOut = new float[Block];
        var goodOut = new float[2 * Block];
        Array.Fill(goodOut, 77f);
        Array.Fill(badOut, 88f);

        Assert.ThrowsExactly<ArgumentException>(() => mixer.Process(badIn, goodOut));
        foreach (float sample in goodOut)
            Assert.AreEqual(77f, sample);

        Assert.ThrowsExactly<ArgumentException>(() => mixer.Process(goodIn, badOut));
        foreach (float sample in badOut)
            Assert.AreEqual(88f, sample);

        // Verify valid settings still work normally after all exceptions.
        Array.Fill(goodIn, 0.2f);
        mixer.Process(goodIn, goodOut); // ramp stored
        mixer.Process(goodIn, goodOut); // ramp out
        mixer.Process(goodIn, goodOut); // steady out
        Assert.AreEqual(0.2f, goodOut[0], 1e-6f);
        Assert.AreEqual(0f, goodOut[Block]);
    }

    private static MixSettings CreateStandardMix() =>
        new MixSettings(4, 3)
            .With(1, 0, new Route(true, 1f, false))
            .With(2, 0, new Route(true, 1f, false))
            .With(0, 1, new Route(true, 1f, false))
            .With(2, 1, new Route(true, 1f, false))
            .With(0, 2, new Route(true, 1f, false))
            .With(1, 2, new Route(true, 1f, false))
            .With(2, 2, new Route(true, 1f, false));

    private static void FillSineInputs(float[] inputs, int blockIndex, float[] amplitudes)
    {
        for (int s = 0; s < amplitudes.Length; s++)
        {
            float amp = amplitudes[s];
            float freq = Frequencies[s];
            int offset = s * Block;
            for (int n = 0; n < Block; n++)
            {
                int frame = blockIndex * Block + n;
                inputs[offset + n] = amp * MathF.Sin(2f * MathF.PI * freq * frame / MixFormat.SampleRate);
            }
        }
    }

    private static float[] RunMixBlocks(MixSettings settings, float[] amplitudes, int blocks)
    {
        var mixer = new Mixer(settings.Sources, settings.Outputs);
        mixer.Apply(settings);
        var inputs = new float[settings.Sources * Block];
        var outputs = new float[settings.Outputs * Block];
        var result = new float[blocks * settings.Outputs * Block];

        for (int b = 0; b < blocks; b++)
        {
            FillSineInputs(inputs, b, amplitudes);
            mixer.Process(inputs, outputs);
            outputs.CopyTo(result, b * settings.Outputs * Block);
        }

        return result;
    }

    private static void AssertBitEqual(float[] expected, float[] actual)
    {
        Assert.HasCount(expected.Length, actual);
        for (int i = 0; i < expected.Length; i++)
            Assert.AreEqual(BitConverter.SingleToInt32Bits(expected[i]), BitConverter.SingleToInt32Bits(actual[i]));
    }

    private static void AssertBitEqualSlice(float[] expected, float[] actual, int outputIndex, int outputCount, int blocks)
    {
        for (int b = 0; b < blocks; b++)
        {
            int start = (b * outputCount + outputIndex) * Block;
            for (int n = 0; n < Block; n++)
            {
                Assert.AreEqual(
                    BitConverter.SingleToInt32Bits(expected[start + n]),
                    BitConverter.SingleToInt32Bits(actual[start + n]));
            }
        }
    }

    private static void VerifyRamp(float[] block, float inputValue, float fromGain, float toGain)
    {
        float maxStep = MathF.Abs(toGain - fromGain) / Block + 1e-6f;
        float prevGain = fromGain;
        for (int n = 0; n < Block; n++)
        {
            float actualGain = block[n] / inputValue;
            Assert.IsLessThanOrEqualTo(maxStep, MathF.Abs(actualGain - prevGain),
                $"Step at sample {n} exceeded limit.");
            prevGain = actualGain;
        }

        Assert.AreEqual(toGain * inputValue, block[Block - 1], 1e-6f);
    }
}
