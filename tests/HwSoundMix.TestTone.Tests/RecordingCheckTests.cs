using System.Text.Json;
using HwSoundMix.TestTone.Cli;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.TestTone.Tests;

[TestClass]
public sealed class RecordingCheckTests
{
    private const string User = "ImaginaryUser934";
    private const string Marker = "session.complete.json";
    private static readonly string[] Files = ["00_master.wav", $"01_mic_{User}.wav", "02_app_A.wav", "03_app_B.wav"];
    private static readonly string[] Exclusion = ["--exclude-track", Files[1], "--exclude-freq", "500"];
    private string root = null!;
    private string Session => Path.Combine(root, "session");
    private string At(string name) => Path.Combine(Session, name);

    [TestInitialize]
    public void Create()
    {
        root = Directory.CreateTempSubdirectory(User).FullName;
        Directory.CreateDirectory(Session);
        Manifest();
        foreach (string file in Files) Wave(file);
    }

    [TestCleanup]
    public void Remove() => Directory.Delete(root, true);

    private void Manifest(int blocks = 100, string[]? files = null) =>
        File.WriteAllText(At(Marker), JsonSerializer.Serialize(new
        {
            version = 1, sampleRate = 48000, channels = 1, bitsPerSample = 16, blockFrames = 480,
            startBlock = 1, endBlock = blocks, totalBlocks = blocks, skippedBlocks = 0, files = files ?? Files
        }));

    private void Wave(string name, int start = 6000, int end = 39000, int leak = 0, int blocks = 100,
        int frequency = 1000, int duration = 4800, double leakHz = 500, int leakStart = 14400, int leakLength = 14400)
    {
        using var w = new BinaryWriter(File.Create(At(name)));
        w.Write("RIFF"u8);
        w.Write(blocks * 960 + 36);
        w.Write("WAVEfmt "u8);
        w.Write(16);
        w.Write((short)1);
        w.Write((short)1);
        w.Write(48000);
        w.Write(96000);
        w.Write((short)2);
        w.Write((short)16);
        w.Write("data"u8);
        w.Write(blocks * 960);
        w.BaseStream.SetLength(44L + blocks * 960);
        void Tone(int offset, int count, double hz, int level)
        {
            w.BaseStream.Position = 44L + offset * 2;
            for (int i = 0; i < count; i++)
                w.Write((short)Math.Round(level * Math.Sin(i * 2 * Math.PI * hz / 48000)));
        }
        Tone(start, duration, frequency, 6000);
        Tone(end, duration, frequency, 6000);
        if (leak != 0) Tone(leakStart, leakLength, leakHz, leak);
    }

    private string Run(int exit, params string[] options)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        int code = Program.Run(["check-recording", Session, .. options], output, error);
        string text = output.ToString() + error;
        Assert.IsFalse(text.Contains(User) || text.Contains(root) || text.Contains(Session));
        Assert.AreEqual(exit, code);
        return text;
    }

    private JsonElement Json(int exit, params string[] options) =>
        JsonSerializer.Deserialize<JsonElement>(Run(exit, [.. options, "--json"]));

    [TestMethod]
    public void ValidSessionRedactsPathsAndSourceLabels()
    {
        var result = Json(0);
        Assert.AreEqual(Files[0], result.GetProperty("referenceTrack").GetString());
        Assert.AreEqual("pass", result.GetProperty("result").GetString());
        Assert.AreEqual(48000L, result.GetProperty("totalSamples").GetInt64());
        Assert.AreEqual(0, result.GetProperty("maxDriftSamples").GetInt64());
        Assert.Contains("00_master.wav", Run(0));
        Assert.Contains("01_mic_redacted.wav", Run(0));
    }

    [TestMethod]
    public void OffsetPlayersCancellingInMasterUseOneSourceForBothEnds()
    {
        // 40.5 ms と 41.5 ms の遅れ。重なる区間では同期音が逆位相になる。
        Manifest(files: Files[..3]);
        File.Delete(At(Files[3]));
        Wave(Files[2], start: 6000 + 1944, end: 39000 + 1992);
        using (var a = new BinaryReader(File.OpenRead(At(Files[1]))))
        using (var b = new BinaryReader(File.OpenRead(At(Files[2]))))
        using (var master = new BinaryWriter(File.OpenWrite(At(Files[0]))))
        {
            a.BaseStream.Position = b.BaseStream.Position = master.BaseStream.Position = 44;
            for (int i = 0; i < 48000; i++) master.Write((short)(a.ReadInt16() + b.ReadInt16()));
        }
        var report = Json(1);
        Assert.AreEqual("01_mic_redacted.wav", report.GetProperty("referenceTrack").GetString());
        Assert.Contains("MISSING_SYNC", report.GetProperty("codes").GetRawText());
        Assert.Contains("DRIFT", report.GetProperty("codes").GetRawText());
        var measured = report.GetProperty("tracks")[2];
        Assert.AreEqual(1944L, measured.GetProperty("startDriftSamples").GetInt64());
        Assert.AreEqual(1992L, measured.GetProperty("endDriftSamples").GetInt64());
        Assert.AreEqual(1992L, report.GetProperty("maxDriftSamples").GetInt64());
        Assert.Contains("referenceTrack=01_mic_redacted.wav", Run(1));
    }

    [TestMethod]
    public void MissingSyncEverywhereLeavesReferenceUnset()
    {
        var report = Json(1, "--sync-freq", "2000");
        Assert.AreEqual(JsonValueKind.Null, report.GetProperty("referenceTrack").ValueKind);
        Assert.AreEqual(JsonValueKind.Null, report.GetProperty("maxDriftSamples").ValueKind);
    }

    [TestMethod]
    public void SignedSingleSampleChangesAtBothEnds()
    {
        Wave(Files[1], start: 6001, end: 38999);
        var t = Json(1).GetProperty("tracks")[1];
        Assert.AreEqual(1L, t.GetProperty("startDriftSamples").GetInt64());
        Assert.AreEqual(-1L, t.GetProperty("endDriftSamples").GetInt64());
        Assert.AreEqual(-1.0 / 48, t.GetProperty("endDriftMs").GetDouble(), 1e-12);
        Assert.AreEqual(1L, Json(0, "--max-drift-samples", "1").GetProperty("maxDriftSamples").GetInt64());
    }

    [TestMethod]
    public void NonIntegerCyclesAndMissingSync()
    {
        foreach (var name in Files) Wave(name, frequency: 1525, duration: 2400);
        Assert.Contains("MISSING_SYNC", Run(1));
        Assert.AreEqual(6000L, Json(0, "--sync-ms", "50", "--sync-freq", "1525")
            .GetProperty("tracks")[0].GetProperty("startSample").GetInt64());
        Wave(Files[2], start: 0, duration: 48000, end: 0);
        Assert.IsTrue(RecordingCheck.Analyze(Session).Tracks[2].StartSample is null);
    }

    [TestMethod]
    public void LeakInOneTrackFailsEvenWhenTheSumCancels()
    {
        Wave(Files[1], leak: 6000);
        Wave(Files[2], leak: 2000);
        Wave(Files[3], leak: -2000);
        var report = Json(1, Exclusion);
        Assert.AreEqual("LEAK", report.GetProperty("codes")[0].GetString());
        Assert.AreEqual(1, report.GetProperty("codes").GetArrayLength());
        Assert.AreEqual(20 * Math.Log10(0.3 * 2000 / 32768),
            report.GetProperty("tracks")[2].GetProperty("leakDbfs").GetDouble(), 0.01);
    }

    [TestMethod]
    public void CoherentSumAloneCanExceedLimit()
    {
        Wave(Files[1], leak: 6000);
        Wave(Files[2], leak: 1);
        Wave(Files[3], leak: 1);
        var codes = Json(1, Exclusion).GetProperty("codes");
        Assert.AreEqual(1, codes.GetArrayLength());
        Assert.AreEqual("SUM_LEAK", codes[0].GetString());
        Run(0, [.. Exclusion, "--max-leak-db", "-90"]);
    }

    [TestMethod]
    [DataRow(70, 700.0, 48000)]
    [DataRow(31, 700.035, 1371429)]
    public void WindowPeakCatchesBriefLeakAndFiftyPpmClockOffset(int seconds, double hz, int length)
    {
        // 全長平均では 1/70 に薄まるか、0.035 Hz の位相差がほぼ一周して打ち消し合う。
        int blocks = seconds * 100;
        int end = seconds * 48000 - 9000;
        Manifest(blocks);
        Wave(Files[0], end: end, blocks: blocks);
        Wave(Files[1], end: end, blocks: blocks, leak: 3000, leakHz: 700, leakStart: 48000, leakLength: 48000);
        Wave(Files[2], end: end, blocks: blocks, leak: 33, leakHz: hz, leakStart: 48000, leakLength: length);
        Wave(Files[3], end: end, blocks: blocks);
        var report = Json(1, "--exclude-track", Files[1], "--exclude-freq", "700");
        Assert.AreEqual(-60, report.GetProperty("tracks")[2].GetProperty("leakDbfs").GetDouble(), 0.2);
        Assert.AreEqual(-60, report.GetProperty("sumLeakDbfs").GetDouble(), 0.2);
        var codes = report.GetProperty("codes").Deserialize<string[]>()!;
        CollectionAssert.AreEquivalent(new[] { "LEAK", "SUM_LEAK" }, codes);
    }

    [TestMethod]
    public void PeaksAtDifferentTimesDoNotAddAndLastPartialWindowIsMeasured()
    {
        Manifest(250);
        Wave(Files[0], blocks: 250, end: 85000);
        Wave(Files[1], blocks: 250, end: 85000, leak: 6000);
        Wave(Files[2], blocks: 250, end: 85000, leak: 1);
        Wave(Files[3], blocks: 250, end: 85000, leak: 1, leakStart: 62400);
        Json(0, Exclusion);
        Wave(Files[3], blocks: 250, end: 85000, leak: 33, leakStart: 96000, leakLength: 24000);
        Assert.AreEqual(-60, Json(1, Exclusion).GetProperty("sumLeakDbfs").GetDouble(), 0.2);
    }

    [TestMethod]
    public void WrongExcludedSourceCannotPassEvenWhenRemainingTracksAreClean()
    {
        Wave(Files[1], leak: 6000, leakHz: 700);
        var report = Json(1, Exclusion);
        Assert.AreEqual("WEAK_EXCLUDED_SOURCE", report.GetProperty("codes")[0].GetString());
        Wave(Files[1], leak: 6000);
        Assert.AreEqual(20 * Math.Log10(0.3 * 6000 / 32768),
            Json(0, Exclusion).GetProperty("excludedSourceDbfs").GetDouble(), 0.01);
        Assert.Contains("excludedSourceDbfs=", Run(0, Exclusion));
    }

    [TestMethod]
    public void UsageIncludesRecordingCheck()
    {
        using var error = new StringWriter();
        Assert.AreEqual(2, Program.Run([], TextWriter.Null, error));
        Assert.Contains("hwtone check-recording <session-dir>", error.ToString());
    }

    [TestMethod]
    [DataRow("missing")]
    [DataRow("malformed")]
    [DataRow("duplicate")]
    [DataRow("part")]
    [DataRow("short")]
    [DataRow("manifestLength")]
    [DataRow("format")]
    [DataRow("absent")]
    [DataRow("traversal")]
    [DataRow("extra")]
    public void BrokenInputIsNeverReportedAsMeasurementFailure(string fault)
    {
        switch (fault)
        {
            case "missing": File.Delete(At(Marker)); break;
            case "malformed": File.WriteAllText(At(Marker), User); break;
            case "duplicate": Manifest(files: [Files[0], Files[1], Files[1]]); break;
            case "part": File.Create(At("extra.wav.part")).Dispose(); break;
            case "short": Wave(Files[1], blocks: 99); break;
            case "manifestLength": Manifest(101); break;
            case "format":
                using (var file = File.OpenWrite(At(Files[1])))
                {
                    file.Position = 22;
                    file.WriteByte(2);
                }
                break;
            case "absent": File.Delete(At(Files[1])); break;
            case "traversal": Manifest(files: [Files[0], "01_mic_../" + User + ".wav"]); break;
            case "extra": Wave("extra.wav"); break;
        }
        Assert.AreEqual("error", Json(2).GetProperty("result").GetString());
        Run(2);
    }

    [TestMethod]
    [DataRow("--exclude-track 01_mic_ImaginaryUser934.wav")]
    [DataRow("--exclude-freq 500")]
    [DataRow("--exclude-track 00_master.wav --exclude-freq 500")]
    [DataRow("--exclude-track unknown.wav --exclude-freq 500")]
    [DataRow("--exclude-track 02_app_A.wav --exclude-freq 500 --exclude-track 03_app_B.wav")]
    [DataRow("--max-drift-samples -1")]
    [DataRow("--sync-freq NaN")]
    [DataRow("--sync-ms 0")]
    [DataRow("--sync-freq 24000")]
    [DataRow("--max-leak-db Infinity")]
    [DataRow("--json --json")]
    [DataRow("--unknown")]
    [DataRow("--sync-ms")]
    public void RejectsInvalidArguments(string args) => Run(2, args.Split(' '));

    [TestMethod]
    public void AllocationsRemainBoundedAcrossLongSilence()
    {
        RecordingCheck.Analyze(Session);
        Manifest(3000);
        foreach (var file in Files) Wave(file, end: 1430000, blocks: 3000);
        long before = GC.GetAllocatedBytesForCurrentThread();
        var report = RecordingCheck.Analyze(Session);
        long used = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.IsTrue(used < 1_000_000, $"allocated {used}");
        Assert.AreEqual(1430000L, report.Tracks[3].EndSample);
        Assert.AreEqual("pass", report.Result);
    }
}
