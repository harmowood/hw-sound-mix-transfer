using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.Mixing.Tests;

[TestClass]
public sealed class MixerBoundaryTests
{
    private const int Block = MixFormat.BlockFrames;

    [TestMethod]
    public void Process_InactiveOutputIsSkippedAndDoesNotMutateStatsOrAffectSiblings()
    {
        var mixer = new Mixer(2, 2);
        var settings = new MixSettings(2, 2)
            .WithAutoReduce(false)
            .With(0, 0, new Route(true, 1.5f, false))
            .With(0, 1, new Route(true, 1.5f, false));
        mixer.Apply(settings);

        var inputs = new float[2 * Block];
        Array.Fill(inputs, 0.9f, 0, Block); // would clip at 1.5x gain (1.35 > 1.0)

        var outputs = new float[2 * Block];
        Array.Fill(outputs, 99f);
        bool[] active = [true, false];

        // Run 3 blocks: output 0 is active (clips), output 1 is inactive (must stay untouched).
        for (int b = 0; b < 3; b++)
        {
            Array.Fill(outputs, 99f);
            mixer.Process(inputs, outputs, active, ReadOnlySpan<int>.Empty);
            for (int n = 0; n < Block; n++)
                Assert.AreEqual(0f, outputs[Block + n]);
        }

        Assert.IsGreaterThan(0L, mixer.GetStats(0).ClippedFrames);
        Assert.AreEqual(new OutputStats(1f, 0), mixer.GetStats(1));

        // When output 1 becomes active, its held buffer must still be clean silence (block 0 output = 0).
        active[1] = true;
        mixer.Process(inputs, outputs, active, ReadOnlySpan<int>.Empty);
        for (int n = 0; n < Block; n++)
            Assert.AreEqual(0f, outputs[Block + n]);
    }

    [TestMethod]
    public void Process_SourceSkipFramesMatchesReferenceWithZeroedPrefixBitExactly()
    {
        var actualMixer = new Mixer(2, 2);
        var refMixer = new Mixer(2, 2);
        var earOnlyRefMixer = new Mixer(2, 2);

        var settings = new MixSettings(2, 2)
            .WithAutoReduce(true)
            .With(0, 0, new Route(true, 0.8f, false))
            .With(1, 0, new Route(true, 0.6f, false))
            .With(0, 1, new Route(true, 0.8f, false))
            .With(1, 1, new Route(true, 0.6f, false));
        actualMixer.Apply(settings);
        refMixer.Apply(settings);
        earOnlyRefMixer.Apply(settings);

        var rawInputs = new float[2 * Block];
        var maskedInputs = new float[2 * Block];
        var actualOut = new float[2 * Block];
        var refOut = new float[2 * Block];
        var earRefOut = new float[2 * Block];

        // Block 0: output 1 skips all 480 of src 0 and first 200 of src 1 (straddling block).
        for (int n = 0; n < Block; n++)
        {
            rawInputs[n] = 0.25f + n * 0.0005f;
            rawInputs[Block + n] = -0.3f + n * 0.0004f;
        }

        Array.Copy(rawInputs, maskedInputs, rawInputs.Length);
        Array.Clear(maskedInputs, 0, Block); // src 0 fully masked for output 1
        Array.Clear(maskedInputs, Block, 200); // src 1 first 200 masked for output 1

        int[] skip =
        [
            // s=0, o=0..1
            0, Block,
            // s=1, o=0..1
            0, 200
        ];

        actualMixer.Process(rawInputs, actualOut, [true, true], skip);
        refMixer.Process(maskedInputs, refOut);
        earOnlyRefMixer.Process(rawInputs, earRefOut);

        AssertSpanBitEqual(earRefOut.AsSpan(0, Block), actualOut.AsSpan(0, Block));
        AssertSpanBitEqual(refOut.AsSpan(Block, Block), actualOut.AsSpan(Block, Block));

        // Block 1: output 1 skips first 120 of src 0, 0 of src 1.
        for (int n = 0; n < Block; n++)
        {
            rawInputs[n] = 0.4f - n * 0.0003f;
            rawInputs[Block + n] = 0.2f + n * 0.0002f;
        }

        Array.Copy(rawInputs, maskedInputs, rawInputs.Length);
        Array.Clear(maskedInputs, 0, 120);

        skip[1] = 120;
        skip[3] = 0;

        actualMixer.Process(rawInputs, actualOut, [true, true], skip);
        refMixer.Process(maskedInputs, refOut);
        earOnlyRefMixer.Process(rawInputs, earRefOut);

        AssertSpanBitEqual(earRefOut.AsSpan(0, Block), actualOut.AsSpan(0, Block));
        AssertSpanBitEqual(refOut.AsSpan(Block, Block), actualOut.AsSpan(Block, Block));

        // Block 2: flush held buffer (no skip) and verify bit-exact match.
        Array.Clear(skip);
        actualMixer.Process(rawInputs, actualOut, [true, true], skip);
        refMixer.Process(rawInputs, refOut);
        earOnlyRefMixer.Process(rawInputs, earRefOut);

        AssertSpanBitEqual(earRefOut.AsSpan(0, Block), actualOut.AsSpan(0, Block));
        AssertSpanBitEqual(refOut.AsSpan(Block, Block), actualOut.AsSpan(Block, Block));
    }

    private static void AssertSpanBitEqual(ReadOnlySpan<float> expected, ReadOnlySpan<float> actual)
    {
        Assert.AreEqual(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.AreEqual(
                BitConverter.SingleToInt32Bits(expected[i]),
                BitConverter.SingleToInt32Bits(actual[i]),
                $"Sample mismatch at {i}: expected {expected[i]}, actual {actual[i]}.");
        }
    }
}
