using System.Buffers.Binary;
using System.Text.Json;
using HwSoundMix.TestTone.Cli;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.TestTone.Tests;

[TestClass]
public sealed class CliTests
{
    private string directory = null!;
    private string WavePath => Path.Combine(directory, "tone.wav");

    [TestInitialize]
    public void CreateDirectory()
    {
        directory = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
    }

    [TestCleanup]
    public void DeleteDirectory() => Directory.Delete(directory, recursive: true);

    [TestMethod]
    public void GeneratesCanonicalWavAndRequiresForceToOverwrite()
    {
        Assert.AreEqual(0, Run("generate", "--out", WavePath).ExitCode);
        byte[] wave = File.ReadAllBytes(WavePath);
        Assert.HasCount(288_044, wave);
        Assert.IsTrue(wave.AsSpan(0, 44).SequenceEqual(Convert.FromHexString(
            "524946462465040057415645666D7420100000000100010080BB000000770100020010006461746100650400")));

        Assert.AreEqual(2, Run("generate", "--out", WavePath).ExitCode);
        CollectionAssert.AreEqual(wave, File.ReadAllBytes(WavePath));
        Assert.AreEqual(0, Run("generate", "--out", WavePath, "--force").ExitCode);
        Assert.AreEqual(0, Run("analyze", WavePath).ExitCode);
    }

    [TestMethod]
    [DataRow(false, 0)] // #7
    [DataRow(true, 1)]  // #8
    public void AnalyzesEachStereoChannel(bool muteRight, int expectedExitCode)
    {
        WriteRecording(bits: 16, channelCount: 2, muteRight: muteRight);
        var result = Run("analyze", WavePath, "--min-tail", "2.5", "--json");
        Assert.AreEqual(expectedExitCode, result.ExitCode);
        using JsonDocument json = JsonDocument.Parse(result.Output);
        JsonElement root = json.RootElement;
        Assert.AreEqual(1, root.GetProperty("schema").GetInt32());
        Assert.AreEqual(48_000, root.GetProperty("sampleRate").GetInt32());
        Assert.AreEqual(muteRight ? "fail" : "pass", root.GetProperty("result").GetString());
        JsonElement channels = root.GetProperty("channels");
        Assert.AreEqual(2, channels.GetArrayLength());
        Assert.AreEqual(0, channels[0].GetProperty("codes").GetArrayLength());
        Assert.AreEqual(2, channels[0].GetProperty("segments").GetArrayLength());
        if (muteRight)
        {
            Assert.AreEqual("NO_SIGNAL", channels[1].GetProperty("codes").EnumerateArray().Single().GetString());
            Assert.AreEqual(0, channels[1].GetProperty("segments").GetArrayLength());
            Assert.AreEqual(JsonValueKind.Null, channels[1].GetProperty("tailSec").ValueKind);
        }
        else
        {
            Assert.AreEqual(0, channels[1].GetProperty("codes").GetArrayLength());
        }
    }

    [TestMethod]
    [DataRow("truncated")]
    [DataRow("oversized data")]
    [DataRow("empty")]
    public void RejectsMalformedWave(string corruption) // #28
    {
        Assert.AreEqual(0, Run("generate", "--out", WavePath).ExitCode);
        byte[] bytes = File.ReadAllBytes(WavePath);
        switch (corruption)
        {
            case "truncated":
                bytes = bytes[..^1];
                break;
            case "oversized data":
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(40), uint.MaxValue);
                break;
            case "empty":
                bytes = [];
                break;
        }
        File.WriteAllBytes(WavePath, bytes);
        AssertInputError("BAD_WAV");
    }

    [TestMethod]
    [DataRow(8, 48_000, 1)]
    [DataRow(16, 96_000, 1)]
    [DataRow(16, 48_000, 3)]
    public void RejectsUnsupportedFormats(int bits, int rate, int channels) // #29
    {
        WriteRecording(bits, rate, channels);
        AssertInputError("UNSUPPORTED_FORMAT");
    }

    [TestMethod]
    [DataRow(16, false, true, 16)]
    [DataRow(24, false, false, 24)]
    [DataRow(24, false, true, 20)]
    [DataRow(32, false, false, 32)]
    [DataRow(32, true, false, 32)]
    [DataRow(32, true, true, 32)]
    public void AcceptsSupportedFormatsAndPaddedUnknownChunks(int bits, bool floatingPoint, bool extensible, int validBits)
    {
        WriteRecording(bits, floatingPoint: floatingPoint, extensible: extensible, validBits: validBits);
        var result = Run("analyze", WavePath, "--json", "--min-tail", "2.5");
        Assert.AreEqual(0, result.ExitCode, result.Output);
    }

    [TestMethod]
    public void RejectsMissingFileWithoutPrintingThePath() => AssertInputError("NOT_FOUND");

    [TestMethod]
    public void RejectsOverlongWave()
    {
        const int frames = 120 * 48_000 + 1;
        Assert.AreEqual(0, Run("generate", "--out", WavePath).ExitCode);
        using (var stream = File.OpenWrite(WavePath))
        using (var writer = new BinaryWriter(stream))
        {
            stream.SetLength(44 + frames * 2);
            stream.Position = 4;
            writer.Write(36 + frames * 2);
            stream.Position = 40;
            writer.Write(frames * 2);
        }
        AssertInputError("TOO_LONG");
        var repeated = Run("analyze", WavePath, "--repeat", "30", "--json");
        Assert.AreEqual(2, repeated.ExitCode);
        Assert.Contains("TOO_LONG", repeated.Output);
    }

    [TestMethod]
    [DataRow("-1")]
    [DataRow("NaN")]
    [DataRow("Infinity")]
    [DataRow("2,5")]
    public void RejectsInvalidTail(string seconds) =>
        Assert.AreEqual(2, Run("analyze", WavePath, "--min-tail", seconds).ExitCode);

    [TestMethod]
    public void AcceptsOptionsInAnyOrder()
    {
        Assert.AreEqual(0, Run("generate", "--force", "--out", WavePath).ExitCode);
        Assert.AreEqual(0, Run("analyze", "--json", "--min-tail", "0", WavePath).ExitCode);
    }

    [TestMethod]
    [DataRow("generate")]
    [DataRow("generate", "--out")]
    [DataRow("generate", "--out", "--force")]
    [DataRow("generate", "--out", "a.wav", "--out", "b.wav")]
    [DataRow("generate", "--out", "", "--out", "b.wav")]
    [DataRow("analyze", "a.wav", "--repeat")]
    [DataRow("analyze", "a.wav", "--repeat", "0")]
    [DataRow("analyze", "a.wav", "--repeat", "31")]
    [DataRow("analyze", "a.wav", "--repeat", "2", "--repeat", "2")]
    [DataRow("analyze")]
    [DataRow("analyze", "a.wav", "b.wav")]
    [DataRow("analyze", "", "b.wav")]
    [DataRow("analyze", "a.wav", "--min-tail")]
    [DataRow("analyze", "a.wav", "--unknown")]
    [DataRow("unknown")]
    public void RejectsInvalidArguments(params string[] args)
    {
        var result = Run(args);
        Assert.AreEqual(2, result.ExitCode);
        Assert.Contains("hwtone analyze", result.Error);
    }

    [TestMethod]
    public void RepeatOnePreservesJsonAndTwoAnalyzesWholeRecording()
    {
        Assert.AreEqual(0, Run("generate", "--out", WavePath).ExitCode);
        Assert.AreEqual(Run("analyze", WavePath, "--json"), Run("analyze", "--repeat", "1", WavePath, "--json"));
        short[] tone = TestToneGenerator.Generate();
        using (var output = File.Create(WavePath))
            WaveFile.Write(output, [.. tone, .. new short[48000], .. tone]);
        var result = Run("analyze", "--repeat", "2", WavePath, "--json");
        Assert.AreEqual(0, result.ExitCode, result.Output);
        using var json = JsonDocument.Parse(result.Output);
        Assert.AreEqual(0, json.RootElement.GetProperty("channels")[0].GetProperty("loss").GetProperty("observedFrames").GetInt32());
        Assert.AreEqual(1, Run("analyze", WavePath).ExitCode);
    }

    [TestMethod]
    public void PrintsMeasurementsWithoutJson()
    {
        Assert.AreEqual(0, Run("generate", "--out", WavePath).ExitCode);
        string output = Run("analyze", WavePath).Output;
        Assert.Contains("440.00 Hz", output);
        Assert.Contains("880.00 Hz", output);
        Assert.Contains("gap 1007 ms", output);
    }

    [TestMethod]
    [DataRow(1, "SEGMENTS")]
    [DataRow(10, "NOISE")]
    public void RejectsSecondMicrophoneMixedOneSecondLater(int divisor, string expectedCode)
    {
        WriteRecording(bits: 16, delayedDivisor: divisor);
        var result = Run("analyze", WavePath, "--min-tail", "2.5", "--json");
        Assert.AreEqual(1, result.ExitCode);
        Assert.Contains(expectedCode, result.Output);
    }

    private void AssertInputError(string code)
    {
        var result = Run("analyze", WavePath, "--json");
        Assert.AreEqual(2, result.ExitCode);
        Assert.IsFalse((result.Output + result.Error).Contains(directory, StringComparison.Ordinal));
        using JsonDocument json = JsonDocument.Parse(result.Output);
        Assert.AreEqual("error", json.RootElement.GetProperty("result").GetString());
        Assert.AreEqual(code, json.RootElement.GetProperty("error").GetString());
        Assert.AreEqual(0, json.RootElement.GetProperty("channels").GetArrayLength());
    }

    private static (int ExitCode, string Output, string Error) Run(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        int exitCode = Program.Run(args, output, error);
        return (exitCode, output.ToString(), error.ToString());
    }

    private void WriteRecording(int bits, int rate = 48_000, int channelCount = 1, bool muteRight = false,
        bool floatingPoint = false, bool extensible = false, int? validBits = null, int delayedDivisor = 0)
    {
        const int lead = 48_000;
        int frames = (delayedDivisor > 0 ? 8 : 7) * 48_000;
        int align = bits / 8 * channelCount;
        int fmtSize = extensible ? 40 : 16;
        int dataSize = frames * align;
        int encoding = floatingPoint ? 3 : 1;
        using var writer = new BinaryWriter(File.Create(WavePath));
        writer.Write("RIFF"u8);
        writer.Write(4 + (8 + fmtSize) + (8 + 4) + (8 + dataSize));
        writer.Write("WAVEfmt "u8);
        writer.Write(fmtSize);
        writer.Write((ushort)(extensible ? 0xfffe : encoding));
        writer.Write((ushort)channelCount);
        writer.Write(rate);
        writer.Write(rate * align);
        writer.Write((ushort)align);
        writer.Write((ushort)bits);
        if (extensible)
        {
            writer.Write((ushort)22);
            writer.Write((ushort)(validBits ?? bits));
            writer.Write(0);
            writer.Write(new Guid(encoding, 0, 0x10, 0x80, 0, 0, 0xaa, 0, 0x38, 0x9b, 0x71).ToByteArray());
        }

        writer.Write("JUNK"u8);
        writer.Write(3);
        writer.Write(new byte[] { 1, 2, 3, 0 });
        writer.Write("data"u8);
        writer.Write(dataSize);
        short[] tone = TestToneGenerator.Generate();
        for (int frame = 0; frame < frames; frame++)
        {
            short sample = frame >= lead && frame < lead + tone.Length ? tone[frame - lead] : (short)0;
            if (delayedDivisor > 0 && frame >= 2 * lead && frame < 2 * lead + tone.Length)
                sample += (short)(tone[frame - 2 * lead] / delayedDivisor);
            for (int channel = 0; channel < channelCount; channel++)
                WriteSample(writer, muteRight && channel == 1 ? (short)0 : sample, bits, floatingPoint);
        }
    }

    private static void WriteSample(BinaryWriter writer, short sample, int bits, bool floatingPoint)
    {
        if (floatingPoint)
        {
            writer.Write(sample / 32_768f);
            return;
        }

        switch (bits)
        {
            case 8:
                writer.Write((byte)(128 + (sample >> 8)));
                break;
            case 16:
                writer.Write(sample);
                break;
            case 24:
                writer.Write((byte)0);
                writer.Write(sample);
                break;
            case 32:
                writer.Write(sample << 16);
                break;
        }
    }
}
