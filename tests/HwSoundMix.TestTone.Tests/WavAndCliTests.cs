using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using HwSoundMix.TestTone;
using HwSoundMix.TestTone.Cli;

namespace HwSoundMix.TestTone.Tests;

[TestClass]
public sealed class WavAndCliTests
{
    private string _tempDir = string.Empty;

    [TestInitialize]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"hwtone_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [TestCleanup]
    public void TearDown()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [TestMethod]
    public void Condition28_TruncatedOversizedAndEmptyWav_BadWavAndExitCode2()
    {
        // 1. Empty file
        string emptyPath = Path.Combine(_tempDir, "empty.wav");
        File.WriteAllBytes(emptyPath, Array.Empty<byte>());
        AssertCliError(emptyPath, WavErrorCodes.BadWav);

        // 2. Truncated WAV
        string validPath = Path.Combine(_tempDir, "valid.wav");
        using (var fs = File.Create(validPath))
        {
            WavFile.WritePcm16Mono(fs, TestToneGenerator.GeneratePcm16(), 48_000);
        }

        byte[] validBytes = File.ReadAllBytes(validPath);
        string truncPath = Path.Combine(_tempDir, "truncated.wav");
        File.WriteAllBytes(truncPath, validBytes[..1000]);
        AssertCliError(truncPath, WavErrorCodes.BadWav);

        // 3. Oversized data chunk declaration (e.g., 1 GB declared in a 100-byte file)
        byte[] oversized = validBytes[..100];
        BinaryPrimitives.WriteUInt32LittleEndian(oversized.AsSpan(4, 4), (uint)(oversized.Length - 8));
        BinaryPrimitives.WriteUInt32LittleEndian(oversized.AsSpan(40, 4), 1_000_000_000u);
        string oversizedPath = Path.Combine(_tempDir, "oversized.wav");
        File.WriteAllBytes(oversizedPath, oversized);
        AssertCliError(oversizedPath, WavErrorCodes.BadWav);
    }

    [TestMethod]
    public void Condition29_UnsupportedFormats_8Bit96kHz3Ch_UnsupportedFormatAndExitCode2()
    {
        string pcm8Path = Path.Combine(_tempDir, "pcm8.wav");
        File.WriteAllBytes(pcm8Path, BuildCustomWav(formatTag: 1, channels: 1, sampleRate: 48_000, bitsPerSample: 8, dataBytes: new byte[100]));
        AssertCliError(pcm8Path, WavErrorCodes.UnsupportedFormat);

        string sr96kPath = Path.Combine(_tempDir, "sr96k.wav");
        File.WriteAllBytes(sr96kPath, BuildCustomWav(formatTag: 1, channels: 1, sampleRate: 96_000, bitsPerSample: 16, dataBytes: new byte[200]));
        AssertCliError(sr96kPath, WavErrorCodes.UnsupportedFormat);

        string ch3Path = Path.Combine(_tempDir, "ch3.wav");
        File.WriteAllBytes(ch3Path, BuildCustomWav(formatTag: 1, channels: 3, sampleRate: 48_000, bitsPerSample: 16, dataBytes: new byte[600]));
        AssertCliError(ch3Path, WavErrorCodes.UnsupportedFormat);
    }

    [TestMethod]
    public void NotFoundAndTooLong_ReturnExpectedErrorCodesAndExitCode2()
    {
        string missingPath = Path.Combine(_tempDir, "does_not_exist.wav");
        AssertCliError(missingPath, WavErrorCodes.NotFound);

        // 120 seconds + 1 sample at 48 kHz mono 16-bit
        int frames = 48_000 * 120 + 1;
        byte[] tooLongWav = BuildCustomWav(formatTag: 1, channels: 1, sampleRate: 48_000, bitsPerSample: 16, dataBytes: new byte[frames * 2]);
        string tooLongPath = Path.Combine(_tempDir, "too_long.wav");
        File.WriteAllBytes(tooLongPath, tooLongWav);
        AssertCliError(tooLongPath, WavErrorCodes.TooLong);
    }

    [TestMethod]
    public void WavReader_SupportsPcm24Pcm32Float32ExtensibleAndSkipsExtraChunks()
    {
        short[] pcm16 = TestToneGenerator.GeneratePcm16();

        // PCM 24-bit with extra JUNK chunk
        byte[] data24 = new byte[pcm16.Length * 3];
        for (int i = 0; i < pcm16.Length; i++)
        {
            int val24 = pcm16[i] << 8;
            data24[i * 3] = (byte)(val24 & 0xFF);
            data24[i * 3 + 1] = (byte)((val24 >> 8) & 0xFF);
            data24[i * 3 + 2] = (byte)((val24 >> 16) & 0xFF);
        }

        byte[] wav24 = BuildCustomWav(1, 1, 48_000, 24, data24, includeJunkChunk: true);
        using (var ms = new MemoryStream(wav24))
        {
            WavAudioData audio = WavFile.Read(ms);
            Assert.IsTrue(TestToneAnalyzer.Analyze(audio.Channels, audio.SampleRate).Passed);
        }

        // PCM 32-bit
        byte[] data32 = new byte[pcm16.Length * 4];
        for (int i = 0; i < pcm16.Length; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(data32.AsSpan(i * 4, 4), pcm16[i] << 16);
        }

        using (var ms = new MemoryStream(BuildCustomWav(1, 1, 48_000, 32, data32)))
        {
            WavAudioData audio = WavFile.Read(ms);
            Assert.IsTrue(TestToneAnalyzer.Analyze(audio.Channels, audio.SampleRate).Passed);
        }

        // IEEE Float 32-bit
        byte[] dataFloat = new byte[pcm16.Length * 4];
        for (int i = 0; i < pcm16.Length; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(dataFloat.AsSpan(i * 4, 4), pcm16[i] / 32768.0f);
        }

        using (var ms = new MemoryStream(BuildCustomWav(3, 1, 48_000, 32, dataFloat)))
        {
            WavAudioData audio = WavFile.Read(ms);
            Assert.IsTrue(TestToneAnalyzer.Analyze(audio.Channels, audio.SampleRate).Passed);
        }

        // WAVE_FORMAT_EXTENSIBLE (IEEE Float 32-bit)
        using (var ms = new MemoryStream(BuildExtensibleWav(isFloat: true, channels: 1, sampleRate: 48_000, bitsPerSample: 32, dataBytes: dataFloat)))
        {
            WavAudioData audio = WavFile.Read(ms);
            Assert.IsTrue(TestToneAnalyzer.Analyze(audio.Channels, audio.SampleRate).Passed);
        }
    }

    [TestMethod]
    public void Cli_GenerateAndAnalyzeRoundTrip_NoOverwriteWithoutForce_AndNoDirectoryPathsInOutput()
    {
        string outPath = Path.Combine(_tempDir, "tone.wav");

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        int exit1 = CliRunner.Run(["generate", "--out", outPath], stdout, stderr);
        Assert.AreEqual(0, exit1);
        Assert.AreEqual(288_044L, new FileInfo(outPath).Length);
        Assert.IsFalse(stdout.ToString().Contains(_tempDir, StringComparison.Ordinal));

        // Without --force, must fail with exit code 2 and not leak directory path.
        stdout = new StringWriter();
        stderr = new StringWriter();
        int exit2 = CliRunner.Run(["generate", "--out", outPath], stdout, stderr);
        Assert.AreEqual(2, exit2);
        Assert.IsFalse(stderr.ToString().Contains(_tempDir, StringComparison.Ordinal));

        // With --force, must overwrite and succeed.
        stdout = new StringWriter();
        stderr = new StringWriter();
        int exit3 = CliRunner.Run(["generate", "--out", outPath, "--force"], stdout, stderr);
        Assert.AreEqual(0, exit3);

        // Analyze with --json must exit 0 and match schema.
        stdout = new StringWriter();
        stderr = new StringWriter();
        int exit4 = CliRunner.Run(["analyze", outPath, "--json"], stdout, stderr);
        Assert.AreEqual(0, exit4);
        string json = stdout.ToString();
        Assert.IsFalse(json.Contains(_tempDir, StringComparison.Ordinal));

        using JsonDocument doc = JsonDocument.Parse(json);
        Assert.AreEqual(1, doc.RootElement.GetProperty("schema").GetInt32());
        Assert.AreEqual("pass", doc.RootElement.GetProperty("result").GetString());
        Assert.AreEqual(48_000, doc.RootElement.GetProperty("sampleRate").GetInt32());
        Assert.AreEqual(1, doc.RootElement.GetProperty("channels").GetArrayLength());
    }

    private void AssertCliError(string path, string expectedErrorCode)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        int exit = CliRunner.Run(["analyze", path, "--json"], stdout, stderr);

        Assert.AreEqual(2, exit, $"Expected exit code 2 for {expectedErrorCode}.");
        string json = stdout.ToString();
        Assert.IsFalse(json.Contains(_tempDir, StringComparison.Ordinal), "JSON output must not contain directory paths.");
        Assert.IsFalse(stderr.ToString().Contains(_tempDir, StringComparison.Ordinal), "stderr must not contain directory paths.");

        using JsonDocument doc = JsonDocument.Parse(json);
        Assert.AreEqual(1, doc.RootElement.GetProperty("schema").GetInt32());
        Assert.AreEqual("error", doc.RootElement.GetProperty("result").GetString());
        Assert.AreEqual(expectedErrorCode, doc.RootElement.GetProperty("error").GetString());
        Assert.AreEqual(0, doc.RootElement.GetProperty("channels").GetArrayLength());
    }

    private static byte[] BuildCustomWav(
        ushort formatTag,
        ushort channels,
        uint sampleRate,
        ushort bitsPerSample,
        byte[] dataBytes,
        bool includeJunkChunk = false)
    {
        using var ms = new MemoryStream();
        ushort blockAlign = (ushort)(channels * (bitsPerSample / 8));
        uint byteRate = sampleRate * blockAlign;
        int junkSize = includeJunkChunk ? 12 : 0; // 8 header + 4 payload
        uint riffSize = (uint)(4 + junkSize + 24 + 8 + dataBytes.Length);

        Span<byte> buf4 = stackalloc byte[4];
        Span<byte> buf2 = stackalloc byte[2];

        ms.Write("RIFF"u8);
        BinaryPrimitives.WriteUInt32LittleEndian(buf4, riffSize);
        ms.Write(buf4);
        ms.Write("WAVE"u8);

        if (includeJunkChunk)
        {
            ms.Write("JUNK"u8);
            BinaryPrimitives.WriteUInt32LittleEndian(buf4, 4);
            ms.Write(buf4);
            ms.Write(new byte[4]);
        }

        ms.Write("fmt "u8);
        BinaryPrimitives.WriteUInt32LittleEndian(buf4, 16);
        ms.Write(buf4);
        BinaryPrimitives.WriteUInt16LittleEndian(buf2, formatTag);
        ms.Write(buf2);
        BinaryPrimitives.WriteUInt16LittleEndian(buf2, channels);
        ms.Write(buf2);
        BinaryPrimitives.WriteUInt32LittleEndian(buf4, sampleRate);
        ms.Write(buf4);
        BinaryPrimitives.WriteUInt32LittleEndian(buf4, byteRate);
        ms.Write(buf4);
        BinaryPrimitives.WriteUInt16LittleEndian(buf2, blockAlign);
        ms.Write(buf2);
        BinaryPrimitives.WriteUInt16LittleEndian(buf2, bitsPerSample);
        ms.Write(buf2);

        ms.Write("data"u8);
        BinaryPrimitives.WriteUInt32LittleEndian(buf4, (uint)dataBytes.Length);
        ms.Write(buf4);
        ms.Write(dataBytes);

        return ms.ToArray();
    }

    private static byte[] BuildExtensibleWav(
        bool isFloat,
        ushort channels,
        uint sampleRate,
        ushort bitsPerSample,
        byte[] dataBytes)
    {
        using var ms = new MemoryStream();
        ushort blockAlign = (ushort)(channels * (bitsPerSample / 8));
        uint byteRate = sampleRate * blockAlign;
        uint riffSize = (uint)(4 + 48 + 8 + dataBytes.Length);

        Span<byte> buf4 = stackalloc byte[4];
        Span<byte> buf2 = stackalloc byte[2];

        ms.Write("RIFF"u8);
        BinaryPrimitives.WriteUInt32LittleEndian(buf4, riffSize);
        ms.Write(buf4);
        ms.Write("WAVE"u8);

        ms.Write("fmt "u8);
        BinaryPrimitives.WriteUInt32LittleEndian(buf4, 40);
        ms.Write(buf4);
        BinaryPrimitives.WriteUInt16LittleEndian(buf2, 0xFFFE);
        ms.Write(buf2);
        BinaryPrimitives.WriteUInt16LittleEndian(buf2, channels);
        ms.Write(buf2);
        BinaryPrimitives.WriteUInt32LittleEndian(buf4, sampleRate);
        ms.Write(buf4);
        BinaryPrimitives.WriteUInt32LittleEndian(buf4, byteRate);
        ms.Write(buf4);
        BinaryPrimitives.WriteUInt16LittleEndian(buf2, blockAlign);
        ms.Write(buf2);
        BinaryPrimitives.WriteUInt16LittleEndian(buf2, bitsPerSample);
        ms.Write(buf2);
        BinaryPrimitives.WriteUInt16LittleEndian(buf2, 22); // cbSize
        ms.Write(buf2);
        BinaryPrimitives.WriteUInt16LittleEndian(buf2, bitsPerSample); // validBitsPerSample
        ms.Write(buf2);
        BinaryPrimitives.WriteUInt32LittleEndian(buf4, 4); // speaker front center
        ms.Write(buf4);

        byte[] subFormat = isFloat
            ? [0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x10, 0x00, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71]
            : [0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x10, 0x00, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71];
        ms.Write(subFormat);

        ms.Write("data"u8);
        BinaryPrimitives.WriteUInt32LittleEndian(buf4, (uint)dataBytes.Length);
        ms.Write(buf4);
        ms.Write(dataBytes);

        return ms.ToArray();
    }
}
