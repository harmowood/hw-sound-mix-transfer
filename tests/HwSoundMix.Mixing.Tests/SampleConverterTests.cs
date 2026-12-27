using Microsoft.VisualStudio.TestTools.UnitTesting;
using static System.Buffers.Binary.BinaryPrimitives;

namespace HwSoundMix.Mixing.Tests;

[TestClass]
public sealed class SampleConverterTests
{
    private const int Block = MixFormat.BlockFrames;

    [TestMethod]
    public void C14_SampleConverterAllocatesZeroBytesAfterWarmup()
    {
        var pcm16Mono = new byte[Block * 2];
        var pcm16Stereo = new byte[Block * 4];
        var f32Mono = new byte[Block * 4];
        var f32Stereo = new byte[Block * 8];
        var mono = new float[Block];
        var pcmOut = new short[Block];

        // Warmup
        SampleConverter.ToMono(pcm16Mono, SampleFormat.Int16, MixFormat.SampleRate, 1, mono);
        SampleConverter.ToMono(pcm16Stereo, SampleFormat.Int16, MixFormat.SampleRate, 2, mono);
        SampleConverter.ToMono(f32Mono, SampleFormat.Float32, MixFormat.SampleRate, 1, mono);
        SampleConverter.ToMono(f32Stereo, SampleFormat.Float32, MixFormat.SampleRate, 2, mono);
        SampleConverter.ToInt16(mono, pcmOut);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1_000; i++)
        {
            SampleConverter.ToMono(pcm16Mono, SampleFormat.Int16, MixFormat.SampleRate, 1, mono);
            SampleConverter.ToMono(pcm16Stereo, SampleFormat.Int16, MixFormat.SampleRate, 2, mono);
            SampleConverter.ToMono(f32Mono, SampleFormat.Float32, MixFormat.SampleRate, 1, mono);
            SampleConverter.ToMono(f32Stereo, SampleFormat.Float32, MixFormat.SampleRate, 2, mono);
            SampleConverter.ToInt16(mono, pcmOut);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.AreEqual(0L, allocated);
    }

    [TestMethod]
    public void C15_Int16FloatMonoStereoMatchWithinOneStepAndAllInt16RoundTrip()
    {
        var pcm16MonoBytes = new byte[Block * 2];
        var pcm16StereoBytes = new byte[Block * 4];
        var f32MonoBytes = new byte[Block * 4];
        var f32StereoBytes = new byte[Block * 8];

        for (int n = 0; n < Block; n++)
        {
            float wave = 0.8f * MathF.Sin(2f * MathF.PI * 500f * n / MixFormat.SampleRate);
            short pcm = (short)Math.Clamp(
                MathF.Round(wave * 32_768f, MidpointRounding.AwayFromZero),
                short.MinValue, short.MaxValue);

            WriteInt16LittleEndian(pcm16MonoBytes.AsSpan(n * 2, 2), pcm);
            WriteInt16LittleEndian(pcm16StereoBytes.AsSpan(n * 4, 2), pcm);
            WriteInt16LittleEndian(pcm16StereoBytes.AsSpan(n * 4 + 2, 2), pcm);
            WriteSingleLittleEndian(f32MonoBytes.AsSpan(n * 4, 4), wave);
            WriteSingleLittleEndian(f32StereoBytes.AsSpan(n * 8, 4), wave);
            WriteSingleLittleEndian(f32StereoBytes.AsSpan(n * 8 + 4, 4), wave);
        }

        var out16M = new float[Block];
        var out16S = new float[Block];
        var out32M = new float[Block];
        var out32S = new float[Block];

        Assert.AreEqual(Block, SampleConverter.ToMono(pcm16MonoBytes, SampleFormat.Int16, MixFormat.SampleRate, 1, out16M));
        Assert.AreEqual(Block, SampleConverter.ToMono(pcm16StereoBytes, SampleFormat.Int16, MixFormat.SampleRate, 2, out16S));
        Assert.AreEqual(Block, SampleConverter.ToMono(f32MonoBytes, SampleFormat.Float32, MixFormat.SampleRate, 1, out32M));
        Assert.AreEqual(Block, SampleConverter.ToMono(f32StereoBytes, SampleFormat.Float32, MixFormat.SampleRate, 2, out32S));

        float oneStep = 1f / 32_768f;
        for (int n = 0; n < Block; n++)
        {
            Assert.AreEqual(out16M[n], out16S[n]);
            Assert.AreEqual(out32M[n], out32S[n]);
            Assert.IsLessThanOrEqualTo(oneStep, MathF.Abs(out16M[n] - out32M[n]));
        }

        // Single-sided stereo is half amplitude (-6 dB).
        var oneSide = new byte[4];
        WriteInt16LittleEndian(oneSide.AsSpan(0, 2), 16_384);
        WriteInt16LittleEndian(oneSide.AsSpan(2, 2), 0);
        var singleOut = new float[1];
        Assert.AreEqual(1, SampleConverter.ToMono(oneSide, SampleFormat.Int16, MixFormat.SampleRate, 2, singleOut));
        Assert.AreEqual(0.25f, singleOut[0]);

        // Round-trip all 65,536 Int16 values: max difference <= 1 step.
        const int allValues = 65_536;
        var allBytes = new byte[allValues * 2];
        for (int i = 0; i < allValues; i++)
            WriteInt16LittleEndian(allBytes.AsSpan(i * 2, 2), (short)(short.MinValue + i));

        var allFloats = new float[allValues];
        var roundTrip = new short[allValues];
        Assert.AreEqual(allValues, SampleConverter.ToMono(allBytes, SampleFormat.Int16, MixFormat.SampleRate, 1, allFloats));
        SampleConverter.ToInt16(allFloats, roundTrip);

        for (int i = 0; i < allValues; i++)
        {
            int original = short.MinValue + i;
            Assert.IsLessThanOrEqualTo(1, Math.Abs(original - roundTrip[i]));
        }
    }

    [TestMethod]
    public void C16_ToInt16ClampsOutOfRangeZeroesNonFiniteAndPreservesTrailingDestination()
    {
        float[] source =
        [
            2f,
            -2f,
            float.MaxValue,
            float.MinValue,
            float.NaN,
            float.PositiveInfinity,
            float.NegativeInfinity,
            0.5f / 32_767f,
            -0.5f / 32_767f,
            0f
        ];
        var destination = new short[source.Length + 2];
        destination[^2] = 1234;
        destination[^1] = -5678;

        SampleConverter.ToInt16(source, destination);

        short[] expected = [32_767, -32_767, 32_767, -32_767, 0, 0, 0, 1, -1, 0, 1234, -5678];
        CollectionAssert.AreEqual(expected, destination);
    }

    [TestMethod]
    public void C17_SampleConverterExceptionsLeaveDestinationUnchanged()
    {
        var bytes4 = new byte[4];
        var destF = new float[4];
        Array.Fill(destF, 42f);

        // Unsupported sample rate, channel count, and format -> NotSupportedException
        Assert.ThrowsExactly<NotSupportedException>(() =>
            SampleConverter.ToMono(bytes4, SampleFormat.Int16, 44_100, 1, destF));
        Assert.ThrowsExactly<NotSupportedException>(() =>
            SampleConverter.ToMono(bytes4, SampleFormat.Int16, 0, 1, destF));
        Assert.ThrowsExactly<NotSupportedException>(() =>
            SampleConverter.ToMono(bytes4, SampleFormat.Int16, MixFormat.SampleRate, 0, destF));
        Assert.ThrowsExactly<NotSupportedException>(() =>
            SampleConverter.ToMono(bytes4, SampleFormat.Int16, MixFormat.SampleRate, -1, destF));
        Assert.ThrowsExactly<NotSupportedException>(() =>
            SampleConverter.ToMono(bytes4, SampleFormat.Int16, MixFormat.SampleRate, 3, destF));
        Assert.ThrowsExactly<NotSupportedException>(() =>
            SampleConverter.ToMono(bytes4, (SampleFormat)99, MixFormat.SampleRate, 1, destF));

        // Partial frame / short destination -> ArgumentException
        Assert.ThrowsExactly<ArgumentException>(() =>
            SampleConverter.ToMono(new byte[3], SampleFormat.Int16, MixFormat.SampleRate, 1, destF));
        Assert.ThrowsExactly<ArgumentException>(() =>
            SampleConverter.ToMono(new byte[6], SampleFormat.Int16, MixFormat.SampleRate, 2, destF));
        Assert.ThrowsExactly<ArgumentException>(() =>
            SampleConverter.ToMono(new byte[6], SampleFormat.Float32, MixFormat.SampleRate, 1, destF));
        Assert.ThrowsExactly<ArgumentException>(() =>
            SampleConverter.ToMono(new byte[12], SampleFormat.Float32, MixFormat.SampleRate, 2, destF));
        Assert.ThrowsExactly<ArgumentException>(() =>
            SampleConverter.ToMono(new byte[10], SampleFormat.Int16, MixFormat.SampleRate, 1, destF)); // 5 frames > dest 4

        foreach (float sample in destF)
            Assert.AreEqual(42f, sample);

        // ToInt16 short destination -> ArgumentException
        var destS = new short[2];
        Array.Fill(destS, (short)777);
        Assert.ThrowsExactly<ArgumentException>(() => SampleConverter.ToInt16([0.1f, 0.2f, 0.3f], destS));
        foreach (short sample in destS)
            Assert.AreEqual((short)777, sample);
    }
}
