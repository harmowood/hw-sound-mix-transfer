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

    private void Wave(string name, int start = 6000, int end = 39000, int blocks = 100,
        int frequency = 1000, int duration = 4800)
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
        Tone(w, start, duration, frequency, 6000);
        Tone(w, end, duration, frequency, 6000);
    }

    private static void Tone(BinaryWriter w, int offset, int count, double hz, int level)
    {
        w.BaseStream.Position = 44L + offset * 2;
        for (int i = 0; i < count; i++)
            w.Write((short)Math.Round(level * Math.Sin(i * 2 * Math.PI * hz / 48000)));
    }

    // 既定の5秒では [96000, 144000) だけが共通の安定区間に完全に収まる。
    private void LeakSession(int blocks = 500, int start = 6000, int? end = null)
    {
        Manifest(blocks);
        foreach (var name in Files) Wave(name, start, end ?? blocks * 480 - 9000, blocks);
    }

    private void PutTone(int track, int level, double hz = 500, int start = 96000, int count = 48000)
    {
        using var w = new BinaryWriter(File.OpenWrite(At(Files[track])));
        Tone(w, start, count, hz, level);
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
        LeakSession();
        PutTone(1, 6000);
        PutTone(2, 2000);
        PutTone(3, -2000);
        var report = Json(1, Exclusion);
        Assert.AreEqual("LEAK", report.GetProperty("codes")[0].GetString());
        Assert.AreEqual(1, report.GetProperty("codes").GetArrayLength());
        Assert.AreEqual(20 * Math.Log10(2000.0 / 32768),
            report.GetProperty("tracks")[2].GetProperty("leakDbfs").GetDouble(), 0.01);
    }

    [TestMethod]
    public void CoherentSumAloneCanExceedLimit()
    {
        LeakSession();
        PutTone(1, 6000);
        // 窓の中央で 1 LSB の音を 150 ms 重ね、個別では基準内、和だけ超過させる。
        PutTone(2, 1, start: 116400, count: 7200);
        PutTone(3, 1, start: 116400, count: 7200);
        var codes = Json(1, Exclusion).GetProperty("codes");
        Assert.AreEqual(1, codes.GetArrayLength());
        Assert.AreEqual("SUM_LEAK", codes[0].GetString());
        Run(0, [.. Exclusion, "--max-leak-db", "-90"]);
    }

    [TestMethod]
    [DataRow(70, 700.0, 48000)]
    [DataRow(33, 700.035, 1371429)]
    public void WindowPeakCatchesBriefLeakAndFiftyPpmClockOffset(int seconds, double hz, int length)
    {
        // 全長平均では 1/70 に薄まるか、0.035 Hz の位相差がほぼ一周して打ち消し合う。
        LeakSession(seconds * 100);
        PutTone(1, 3000, 700);
        PutTone(2, 33, hz, count: length);
        var report = Json(1, "--exclude-track", Files[1], "--exclude-freq", "700");
        Assert.AreEqual(-60, report.GetProperty("tracks")[2].GetProperty("leakDbfs").GetDouble(), 0.2);
        Assert.AreEqual(-60, report.GetProperty("sumLeakDbfs").GetDouble(), 0.2);
        var codes = report.GetProperty("codes").Deserialize<string[]>()!;
        CollectionAssert.AreEquivalent(new[] { "LEAK", "SUM_LEAK" }, codes);
    }

    [TestMethod]
    public void PeaksInDifferentSteadyWindowsDoNotAdd()
    {
        LeakSession(600);
        PutTone(1, 6000, count: 96000);
        PutTone(2, 1, start: 116400, count: 7200);
        PutTone(3, 1, start: 164400, count: 7200);
        var report = Json(0, Exclusion);
        foreach (int i in new[] { 2, 3 })
            Assert.AreEqual(report.GetProperty("sumLeakDbfs").GetDouble(),
                report.GetProperty("tracks")[i].GetProperty("leakDbfs").GetDouble(), 0.01);
    }

    [TestMethod]
    public void WrongExcludedSourceCannotPassEvenWhenRemainingTracksAreClean()
    {
        LeakSession();
        PutTone(1, 6000, 700);
        var report = Json(1, Exclusion);
        Assert.AreEqual("WEAK_EXCLUDED_SOURCE", report.GetProperty("codes")[0].GetString());
        PutTone(1, 6000);
        Assert.AreEqual(20 * Math.Log10(6000.0 / 32768),
            Json(0, Exclusion).GetProperty("excludedSourceDbfs").GetDouble(), 0.01);
        Assert.Contains("excludedSourceDbfs=", Run(0, Exclusion));
    }

    [TestMethod]
    public void OffGridStartsAndStopsDoNotLeakIntoAnyOtherSource()
    {
        LeakSession();
        int[] frequencies = [500, 700, 1100];
        for (int i = 0; i < frequencies.Length; i++)
            PutTone(i + 1, 3277, frequencies[i], start: 48000 + 137, count: 3 * 48000 - 274);
        for (int i = 0; i < frequencies.Length; i++)
        {
            var report = Json(0, "--exclude-track", Files[i + 1], "--exclude-freq", frequencies[i].ToString());
            Assert.AreEqual(0, report.GetProperty("codes").GetArrayLength());
            Assert.AreEqual(-20, report.GetProperty("excludedSourceDbfs").GetDouble(), 0.01);
        }
    }

    [TestMethod]
    public void SyncAcrossWindowEdgesAndPartialTailStillAlign()
    {
        LeakSession(520, start: 45600, end: 237600);
        PutTone(1, 3277, 500);
        PutTone(2, 3277, 700);
        PutTone(3, 3277, 1100);
        var report = Json(0, "--exclude-track", Files[3], "--exclude-freq", "1100");
        Assert.AreEqual(0, report.GetProperty("codes").GetArrayLength());
        foreach (var t in report.GetProperty("tracks").EnumerateArray())
            Assert.AreEqual(237600L, t.GetProperty("endSample").GetInt64());
    }

    [TestMethod]
    public void DetunedOwnToneDoesNotLookLikeLeakFromAnotherSource()
    {
        LeakSession(600);
        PutTone(1, 3277, 500, count: 96000);
        PutTone(2, 3277, 700.035, count: 96000);
        var report = Json(0, Exclusion);
        Assert.IsTrue(report.GetProperty("tracks")[2].GetProperty("leakDbfs").GetDouble() <= -96);
    }

    [TestMethod]
    [DataRow(500, true)]
    [DataRow(100, false)]
    [DataRow(380, false)]
    public void NoCommonFullWindowCannotPassOrReportLeak(int blocks, bool missing)
    {
        // 3.8 秒では余白を引いた長さが 1 秒を超えても窓の境界が合わない。
        LeakSession(blocks);
        if (missing)
        {
            Wave(Files[3], end: 231000, blocks: blocks, duration: 0);
            PutTone(2, 3277);
        }
        var report = Json(1, Exclusion);
        Assert.AreEqual("fail", report.GetProperty("result").GetString());
        string[] expected = missing ? ["MISSING_SYNC", "NO_LEAK_WINDOW"] : ["NO_LEAK_WINDOW"];
        CollectionAssert.AreEquivalent(expected, report.GetProperty("codes").Deserialize<string[]>()!);
        Assert.AreEqual(JsonValueKind.Null, report.GetProperty("excludedSourceDbfs").ValueKind);
        Assert.AreEqual(JsonValueKind.Null, report.GetProperty("sumLeakDbfs").ValueKind);
        foreach (var t in report.GetProperty("tracks").EnumerateArray())
            Assert.AreEqual(JsonValueKind.Null, t.GetProperty("leakDbfs").ValueKind);
    }

    [TestMethod]
    public void OnlyWindowsInsideEverySourcesMarginsAreCompared()
    {
        LeakSession(700);
        // 3 番だけ開始が遅く終了が早い。共通の完全窓は [3秒, 4秒) だけ。
        Wave(Files[3], start: 48137, end: 287863, blocks: 700);
        PutTone(1, 3277, start: 144000);
        PutTone(2, 3277, start: 96000);
        PutTone(2, 3277, start: 192000);
        var report = Json(0, [.. Exclusion, "--max-drift-samples", "48000"]);
        Assert.AreEqual(JsonValueKind.Null, report.GetProperty("sumLeakDbfs").ValueKind);
    }

    [TestMethod]
    public void LongOpeningSyncExtendsTheLeadingMargin()
    {
        Manifest(900);
        foreach (var name in Files) Wave(name, start: 45600, end: 360000, blocks: 900, duration: 57600);
        PutTone(1, 3277, start: 144000);
        // 2 秒目の境界から始まる窓には 1.2 秒の開始同期音の末尾が残っている。
        PutTone(2, 3277, start: 120000, count: 12000);
        var report = Json(0, [.. Exclusion, "--sync-ms", "1200"]);
        Assert.AreEqual(JsonValueKind.Null, report.GetProperty("sumLeakDbfs").ValueKind);
    }

    [TestMethod]
    public void MissingMasterSyncStillAllowsLeakCheckAcrossOffsetSources()
    {
        LeakSession();
        Wave(Files[0], end: 231000, blocks: 500, duration: 0);
        Wave(Files[2], start: 7944, end: 232944, blocks: 500);
        PutTone(1, 3277);
        PutTone(2, 33);
        var report = Json(1, Exclusion);
        CollectionAssert.AreEquivalent(new[] { "MISSING_SYNC", "DRIFT", "LEAK", "SUM_LEAK" },
            report.GetProperty("codes").Deserialize<string[]>()!);
        Assert.AreEqual(1944L, report.GetProperty("maxDriftSamples").GetInt64());
        Assert.AreEqual(-60, report.GetProperty("sumLeakDbfs").GetDouble(), 0.2);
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
