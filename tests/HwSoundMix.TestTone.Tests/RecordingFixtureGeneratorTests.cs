using System.Buffers.Binary;
using System.Text.Json;
using HwSoundMix.TestTone.Cli;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.TestTone.Tests;

[TestClass]
public sealed class RecordingFixtureGeneratorTests
{
    private const string Marker = "session.complete.json";
    private const string User = "ImaginaryUser934";
    private string root = null!;

    [TestInitialize]
    public void Create() => root = Directory.CreateTempSubdirectory(User).FullName;

    [TestCleanup]
    public void Remove() => Directory.Delete(root, true);

    private string PathOf(string name) => Path.Combine(root, name);

    private static (int Exit, string Output, string Error) RunCli(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        int exit = Program.Run(args, output, error);
        return (exit, output.ToString(), error.ToString());
    }

    [TestMethod]
    public void WritesExpectedHeaderLayoutAndSamples()
    {
        using var stream = new MemoryStream();
        var options = new RecordingFixtureOptions(FrequencyHz: 700, DurationSeconds: 5, SyncFrequencyHz: 1000, SyncMs: 100);
        RecordingFixtureGenerator.Write(stream, options);

        byte[] wav = stream.ToArray();
        const int totalSamples = 5 * 48_000;
        Assert.AreEqual(44 + totalSamples * 2, wav.Length);
        Assert.AreEqual("RIFF", System.Text.Encoding.ASCII.GetString(wav, 0, 4));
        Assert.AreEqual((uint)(totalSamples * 2 + 36), BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(4, 4)));
        Assert.AreEqual("WAVEfmt ", System.Text.Encoding.ASCII.GetString(wav, 8, 8));
        Assert.AreEqual((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(20, 2)));
        Assert.AreEqual((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(22, 2)));
        Assert.AreEqual(48_000u, BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(24, 4)));
        Assert.AreEqual((ushort)16, BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(34, 2)));
        Assert.AreEqual((uint)(totalSamples * 2), BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(40, 4)));

        short SampleAt(int index) => BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(44 + index * 2, 2));

        // Leading silence and start sync (phase 0 at 4800).
        Assert.AreEqual((short)0, SampleAt(0));
        Assert.AreEqual((short)0, SampleAt(4799));
        Assert.AreEqual((short)0, SampleAt(4800));
        Assert.AreEqual((short)Math.Round(3276.7 * Math.Sin(Math.Tau * 1000.0 / 48_000)), SampleAt(4801));
        Assert.AreEqual((short)0, SampleAt(9600));

        // Gap before central tone, central 700 Hz tone (phase 0 at 48000).
        Assert.AreEqual((short)0, SampleAt(47_999));
        Assert.AreEqual((short)0, SampleAt(48_000));
        Assert.AreEqual((short)Math.Round(3276.7 * Math.Sin(Math.Tau * 700.0 / 48_000)), SampleAt(48_001));
        Assert.AreEqual((short)0, SampleAt(totalSamples - 48_000));

        // End sync at [totalSamples - 9600, totalSamples - 4800) and trailing silence.
        int endSyncStart = totalSamples - 9600;
        Assert.AreEqual((short)0, SampleAt(endSyncStart - 1));
        Assert.AreEqual((short)0, SampleAt(endSyncStart));
        Assert.AreEqual((short)Math.Round(3276.7 * Math.Sin(Math.Tau * 1000.0 / 48_000)), SampleAt(endSyncStart + 1));
        Assert.AreEqual((short)0, SampleAt(totalSamples - 4800));
        Assert.AreEqual((short)0, SampleAt(totalSamples - 1));
    }

    [TestMethod]
    public void GeneratedFixturesRoundTripThroughCheckRecording()
    {
        string session = PathOf("session");
        Directory.CreateDirectory(session);
        string[] files = ["00_master.wav", "01_mic_src1.wav", "02_app_src2.wav", "03_app_src3.wav"];
        int[] freqs = [500, 700, 1100];
        const int seconds = 5;
        const int blocks = seconds * 100;

        for (int i = 0; i < freqs.Length; i++)
        {
            var (exit, _, err) = RunCli(
                "generate-recording", "--out", Path.Combine(session, files[i + 1]),
                "--freq", freqs[i].ToString(), "--duration", seconds.ToString());
            Assert.AreEqual(0, exit, err);
        }

        // Sum all 3 tracks into 00_master.wav.
        using (var s1 = new BinaryReader(File.OpenRead(Path.Combine(session, files[1]))))
        using (var s2 = new BinaryReader(File.OpenRead(Path.Combine(session, files[2]))))
        using (var s3 = new BinaryReader(File.OpenRead(Path.Combine(session, files[3]))))
        using (var master = new BinaryWriter(File.Create(Path.Combine(session, files[0]))))
        {
            master.Write(s1.ReadBytes(44));
            s2.BaseStream.Position = s3.BaseStream.Position = 44;
            for (int n = 0; n < seconds * 48_000; n++)
            {
                int sum = s1.ReadInt16() + s2.ReadInt16() + s3.ReadInt16();
                master.Write((short)Math.Clamp(sum, short.MinValue, short.MaxValue));
            }
        }

        File.WriteAllText(Path.Combine(session, Marker), JsonSerializer.Serialize(new
        {
            version = 1, sampleRate = 48000, channels = 1, bitsPerSample = 16, blockFrames = 480,
            startBlock = 1, endBlock = blocks, totalBlocks = blocks, skippedBlocks = 0, files
        }));

        for (int i = 0; i < freqs.Length; i++)
        {
            var (exit, output, err) = RunCli(
                "check-recording", session,
                "--exclude-track", files[i + 1],
                "--exclude-freq", freqs[i].ToString(),
                "--json");
            Assert.AreEqual(0, exit, $"{err}\n{output}");
            using var doc = JsonDocument.Parse(output);
            var report = doc.RootElement;
            Assert.AreEqual("pass", report.GetProperty("result").GetString());
            Assert.AreEqual(0L, report.GetProperty("maxDriftSamples").GetInt64());
            Assert.AreEqual(-20.0, report.GetProperty("excludedSourceDbfs").GetDouble(), 0.2);
            var sumLeak = report.GetProperty("sumLeakDbfs");
            Assert.IsTrue(sumLeak.ValueKind == JsonValueKind.Null || sumLeak.GetDouble() <= -96.0);
        }
    }

    [TestMethod]
    public void StreamingAllocationIsBoundedForLongDuration()
    {
        // Warm up JIT before measuring.
        RecordingFixtureGenerator.Write(Stream.Null, new RecordingFixtureOptions(500, DurationSeconds: 5));
        long before = GC.GetAllocatedBytesForCurrentThread();
        RecordingFixtureGenerator.Write(Stream.Null, new RecordingFixtureOptions(500, DurationSeconds: 60));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.IsTrue(allocated < 200_000, $"Expected streaming allocation < 200 KB, got {allocated} bytes.");
    }

    [TestMethod]
    public void ForceProtectsExistingFileAndErrorsDoNotLeakPath()
    {
        string target = PathOf("fixture.wav");
        var first = RunCli("generate-recording", "--out", target, "--freq", "500", "--duration", "5");
        Assert.AreEqual(0, first.Exit, first.Error);
        long originalLength = new FileInfo(target).Length;

        var refused = RunCli("generate-recording", "--out", target, "--freq", "700", "--duration", "5");
        Assert.AreEqual(2, refused.Exit);
        Assert.IsFalse(refused.Error.Contains(User) || refused.Error.Contains(root));
        Assert.AreEqual(originalLength, new FileInfo(target).Length);

        var overwritten = RunCli("generate-recording", "--out", target, "--freq", "700", "--duration", "6", "--force");
        Assert.AreEqual(0, overwritten.Exit, overwritten.Error);
        Assert.AreEqual(44 + 6 * 48_000 * 2, new FileInfo(target).Length);
    }

    [TestMethod]
    [DataRow("generate-recording")]
    [DataRow("generate-recording --out x.wav")]
    [DataRow("generate-recording --freq 500")]
    [DataRow("generate-recording --out x.wav --freq 0")]
    [DataRow("generate-recording --out x.wav --freq 24000")]
    [DataRow("generate-recording --out x.wav --freq NaN")]
    [DataRow("generate-recording --out x.wav --freq 500 --duration 4")]
    [DataRow("generate-recording --out x.wav --freq 500 --duration 3601")]
    [DataRow("generate-recording --out x.wav --freq 500 --sync-ms 0")]
    [DataRow("generate-recording --out x.wav --freq 500 --sync-ms 801")]
    [DataRow("generate-recording --out x.wav --freq 500 --sync-freq 10")]
    [DataRow("generate-recording --out x.wav --freq 500 --sync-freq 23990")]
    [DataRow("generate-recording --out x.wav --freq 1000")]
    [DataRow("generate-recording --out x.wav --freq 700 --sync-freq 700")]
    [DataRow("generate-recording --out x.wav --freq 500 --freq 700")]
    [DataRow("generate-recording --out x.wav --freq 500 --unknown")]
    public void RejectsInvalidOptionsWithoutCreatingFile(string commandLine)
    {
        string[] args = commandLine.Split(' ');
        string outPath = PathOf("should_not_exist.wav");
        for (int i = 0; i < args.Length; i++)
            if (args[i] == "x.wav") args[i] = outPath;

        var result = RunCli(args);
        Assert.AreEqual(2, result.Exit);
        Assert.IsFalse(result.Error.Contains(User) || result.Error.Contains(root));
        Assert.IsFalse(File.Exists(outPath));
    }

    [TestMethod]
    public void WriteFailureWithForcePreservesExistingFileAndCleansTempFile()
    {
        string target = PathOf("existing.wav");
        byte[] original = [1, 2, 3, 4, 5, 6, 7, 8];
        File.WriteAllBytes(target, original);

        using var output = new StringWriter();
        using var error = new StringWriter();
        int exit = Program.Run(
            ["generate-recording", "--out", target, "--freq", "500", "--duration", "5", "--force"],
            output,
            error,
            (stream, _) =>
            {
                stream.Write([99, 100, 101]);
                throw new IOException("Simulated disk full");
            });

        Assert.AreEqual(2, exit);
        Assert.IsFalse(error.ToString().Contains(User) || error.ToString().Contains(root));
        CollectionAssert.AreEqual(original, File.ReadAllBytes(target));
        CollectionAssert.AreEqual(new[] { "existing.wav" }, Directory.GetFiles(root).Select(Path.GetFileName).Order().ToArray());
    }

    [TestMethod]
    public void UsageIncludesGenerateRecording()
    {
        var result = RunCli();
        Assert.AreEqual(2, result.Exit);
        Assert.Contains("hwtone generate-recording --out <file> --freq <Hz>", result.Error);
    }
}
