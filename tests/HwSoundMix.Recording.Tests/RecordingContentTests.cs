using System.Text.Json;
using static HwSoundMix.Recording.Tests.Sessions;
using static HwSoundMix.Recording.Tests.Signals;

namespace HwSoundMix.Recording.Tests;

// docs/specs/m4-recording.md の「機器を使わない確認条件」1・2・7。
[TestClass]
public sealed class RecordingContentTests
{
    private const double LeakLimitDb = -96;
    private static readonly int[] Hz = [500, 700, 1_100];

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public void Cond01_MasterAndStemsShareTimelineWithoutLeakage()
    {
        // 利用者名に見立てた架空の名前を、保存先のパスに含める。
        const string fictionalUser = "FictionalUser7d3f";
        using var temp = new TempFolder();
        string parent = Directory.CreateDirectory(Path.Combine(temp.FullPath, fictionalUser)).FullName;
        float[][] tones = [.. Hz.Select(hz => Tone(hz, 0.25f, MixFormat.SampleRate))];
        string directory = RecordOneSecond(parent, tones, firstBlock: 1_234);
        Assert.Contains(fictionalUser, directory);

        CollectionAssert.AreEqual(ThreeTrackFiles.Append("session.complete.json").ToArray(), FileNames(directory));
        short[][] files = [.. ThreeTrackFiles.Select(f => Wav.Read(Path.Combine(directory, f)))];
        foreach (short[] file in files)
            Assert.HasCount(MixFormat.SampleRate, file);

        for (int t = 0; t < Hz.Length; t++)
        {
            CollectionAssert.AreEqual(ToInt16(tones[t]), files[t + 1]);
            float[] stem = ToFloat(files[t + 1]);
            foreach (int hz in Hz)
            {
                double db = Db(stem, hz);
                TestContext.WriteLine($"{ThreeTrackFiles[t + 1]} {hz} Hz: {db:F1} dBFS");
                if (hz == Hz[t])
                    Assert.AreEqual(20 * Math.Log10(0.25), db, 0.01);
                else
                    Assert.IsLessThanOrEqualTo(LeakLimitDb, db);
            }
        }

        float[] sum = [.. Enumerable.Range(0, MixFormat.SampleRate).Select(n => tones[0][n] + tones[1][n] + tones[2][n])];
        CollectionAssert.AreEqual(ToInt16(sum), files[0]);

        string marker = File.ReadAllText(Path.Combine(directory, "session.complete.json"));
        TestContext.WriteLine(marker);
        using JsonDocument json = JsonDocument.Parse(marker);
        JsonElement root = json.RootElement;
        Assert.AreEqual(1_234, root.GetProperty("startBlock").GetInt64());
        Assert.AreEqual(1_333, root.GetProperty("endBlock").GetInt64());
        Assert.AreEqual(100, root.GetProperty("totalBlocks").GetInt64());
        Assert.AreEqual(0, root.GetProperty("skippedBlocks").GetInt64());
        CollectionAssert.AreEqual(ThreeTrackFiles,
            root.GetProperty("files").EnumerateArray().Select(f => f.GetString()).ToArray());
        // 決めた項目だけを持つ。絶対パスや利用者名が入る項目はない。
        CollectionAssert.AreEquivalent(
            new[] { "version", "sampleRate", "channels", "bitsPerSample", "blockFrames",
                "startBlock", "endBlock", "totalBlocks", "skippedBlocks", "files" },
            root.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.DoesNotContain(fictionalUser, marker);
        Assert.IsTrue(RecordingSessionInspector.IsCompleteSession(directory));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    public void Cond02_ExcludedTrackDoesNotRemainInOtherStems(int excluded)
    {
        using var temp = new TempFolder();
        string directory = RecordOneSecond(temp.FullPath, [.. Hz.Select(hz => Tone(hz, 0.25f, MixFormat.SampleRate))], 0);

        var remix = new float[MixFormat.SampleRate];
        for (int t = 0; t < Hz.Length; t++)
        {
            if (t == excluded)
                continue;
            float[] stem = ToFloat(Wav.Read(Path.Combine(directory, ThreeTrackFiles[t + 1])));
            double db = Db(stem, Hz[excluded]);
            TestContext.WriteLine($"{ThreeTrackFiles[t + 1]} {Hz[excluded]} Hz: {db:F1} dBFS");
            Assert.IsLessThanOrEqualTo(LeakLimitDb, db);
            for (int n = 0; n < remix.Length; n++)
                remix[n] += stem[n];
        }

        double mixed = Db(remix, Hz[excluded]);
        TestContext.WriteLine($"再合成 {Hz[excluded]} Hz: {mixed:F1} dBFS");
        Assert.IsLessThanOrEqualTo(LeakLimitDb, mixed);
        for (int t = 0; t < Hz.Length; t++)
            if (t != excluded)
                Assert.AreEqual(20 * Math.Log10(0.25), Db(remix, Hz[t]), 0.01);
    }

    [TestMethod]
    public void Cond07_FifteenMinutesKeepSyncTonesAlignedWithoutAllocation()
    {
        const int blocks = 90_000, syncBlocks = 10, warmup = 1_000;
        const int firstSync = 10, lastSync = blocks - 20;
        float[] sync = Tone(1_000, 0.2f, syncBlocks * Block);
        // どの音も1ブロックに整数周期が入るので、中間は同じブロックの繰り返しになる。
        float[][] middle = [.. Hz.Select(hz => Tone(hz, 0.05f, Block))];
        float[] middlePacked = Pack(middle, 0);
        float[] silencePacked = new float[3 * Block];
        float[][] syncPacked = [.. Enumerable.Range(0, syncBlocks).Select(b => Pack([sync, sync, sync], b))];

        float[] BlockAt(int b) => b switch
        {
            >= firstSync and < firstSync + syncBlocks => syncPacked[b - firstSync],
            >= lastSync and < lastSync + syncBlocks => syncPacked[b - lastSync],
            < firstSync + 2 * syncBlocks or >= lastSync - syncBlocks => silencePacked,
            _ => middlePacked
        };

        var files = new MemoryFileSystem();
        using RecordingSessionCore session = Start(Path.GetTempPath(), files);
        int rejected = 0;
        long before = 0;
        for (int b = 0; b < blocks; b++)
        {
            if (b == warmup)
                before = GC.GetAllocatedBytesForCurrentThread();
            var deadline = new Deadline();
            while (session.PendingBlocks > 256)
            {
                if (session.Failure != RecordingFailureKind.None || deadline.Expired)
                    Assert.Fail($"ブロック{b}で書き込みが進みません（{session.Failure}）");
                Thread.Yield();
            }
            if (!session.TryEnqueueBlock(b, BlockAt(b)))
                rejected++;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        RecordingStopReport report = session.Stop(timeout: Watchdog);

        Assert.AreEqual(0, rejected);
        Assert.AreEqual(0L, allocated, "音声スレッドの割り当て");
        Assert.AreEqual(RecordingStopOutcome.Succeeded, report.Outcome);
        Assert.AreEqual(new RecordingStats(0, blocks - 1, blocks, 0, 0), report.Stats);
        CollectionAssert.AreEqual(ThreeTrackFiles.Append("session.complete.json").ToArray(), files.Names);

        for (int f = 0; f < ThreeTrackFiles.Length; f++)
        {
            MemoryFile file = files[ThreeTrackFiles[f]];
            Assert.IsTrue(file.Flushed && file.Closed);
            short[] samples = Wav.Parse(file.ToArray());
            Assert.HasCount(43_200_000, samples);

            short[] Mix(Func<int, float[]> source) => ToInt16(f > 0 ? source(f - 1)
                : [.. Enumerable.Range(0, source(0).Length).Select(n => source(0)[n] + source(1)[n] + source(2)[n])]);
            short[] expectedSync = Mix(_ => sync);
            short[] expectedMiddle = Mix(t => middle[t]);
            int start = samples.AsSpan().IndexOf(expectedSync);
            int end = samples.AsSpan().LastIndexOf(expectedSync);
            TestContext.WriteLine($"{ThreeTrackFiles[f]}: {samples.Length}フレーム、開始同期音 {start}、終了同期音 {end}");
            Assert.AreEqual(firstSync * Block, start);
            Assert.AreEqual(lastSync * Block, end);

            // 同期音の間と前後も、全フレームを期待値と比べる。
            for (int b = 0; b < blocks; b++)
            {
                ReadOnlySpan<short> actual = samples.AsSpan(b * Block, Block);
                float[] input = BlockAt(b);
                bool same = ReferenceEquals(input, middlePacked) ? actual.SequenceEqual(expectedMiddle)
                    : ReferenceEquals(input, silencePacked) ? !actual.ContainsAnyExcept((short)0)
                    : actual.SequenceEqual(expectedSync.AsSpan((b < blocks / 2 ? b - firstSync : b - lastSync) * Block, Block));
                if (!same)
                    Assert.Fail($"{ThreeTrackFiles[f]}：ブロック{b}の音が違います");
            }
        }
        TestContext.WriteLine($"音声スレッドの割り当て: {allocated}バイト（{blocks - warmup}ブロック）");
    }

    [TestMethod]
    public void SkippedBlocksBecomeSilenceOnEveryTrack()
    {
        using var temp = new TempFolder();
        float[][] tones = [.. Hz.Select(hz => Tone(hz, 0.25f, Block))];
        float[] packed = Pack(tones, 0);
        string directory;
        using (RecordingSessionCore session = Start(temp.FullPath))
        {
            foreach (long index in new long[] { 100, 101, 105, 107 })
                Assert.IsTrue(session.TryEnqueueBlock(index, packed));
            RecordingStopReport report = session.Stop(timeout: Watchdog);
            Assert.AreEqual(RecordingStopOutcome.Succeeded, report.Outcome);
            Assert.AreEqual(new RecordingStats(100, 107, 8, 4, 0), report.Stats);
            directory = session.SessionDirectory!;
        }

        bool[] hasSound = [true, true, false, false, false, true, false, true];
        float[] sum = [.. Enumerable.Range(0, Block).Select(n => tones[0][n] + tones[1][n] + tones[2][n])];
        float[][] sources = [sum, .. tones];
        for (int f = 0; f < ThreeTrackFiles.Length; f++)
        {
            short[] expected = [.. hasSound.SelectMany(on => on ? ToInt16(sources[f]) : new short[Block])];
            CollectionAssert.AreEqual(expected, Wav.Read(Path.Combine(directory, ThreeTrackFiles[f])));
        }
        using JsonDocument json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, "session.complete.json")));
        Assert.AreEqual(4, json.RootElement.GetProperty("skippedBlocks").GetInt64());
        Assert.AreEqual(8, json.RootElement.GetProperty("totalBlocks").GetInt64());
        Assert.IsTrue(RecordingSessionInspector.IsCompleteSession(directory));
    }

    [TestMethod]
    public void EmptySessionCompletesWithEmptyTracks()
    {
        using var temp = new TempFolder();
        using RecordingSessionCore session = Start(temp.FullPath);
        RecordingStopReport report = session.Stop(timeout: Watchdog);
        Assert.AreEqual(RecordingStopOutcome.Succeeded, report.Outcome);
        Assert.AreEqual(new RecordingStats(null, null, 0, 0, 0), report.Stats);
        foreach (string file in ThreeTrackFiles)
            Assert.IsEmpty(Wav.Read(Path.Combine(session.SessionDirectory!, file)));
        Assert.IsTrue(RecordingSessionInspector.IsCompleteSession(session.SessionDirectory!));
    }

    private static string RecordOneSecond(string parent, float[][] tones, long firstBlock)
    {
        using RecordingSessionCore session = Start(parent);
        for (int b = 0; b < MixFormat.SampleRate / Block; b++)
            Assert.IsTrue(session.TryEnqueueBlock(firstBlock + b, Pack(tones, b)));
        RecordingStopReport report = session.Stop(timeout: Watchdog);
        Assert.AreEqual(RecordingStopOutcome.Succeeded, report.Outcome);
        Assert.AreEqual(new RecordingStats(firstBlock, firstBlock + 99, 100, 0, 0), report.Stats);
        Assert.AreEqual(Path.Combine(parent, "20270102_030405"), session.SessionDirectory);
        return session.SessionDirectory!;
    }
}
