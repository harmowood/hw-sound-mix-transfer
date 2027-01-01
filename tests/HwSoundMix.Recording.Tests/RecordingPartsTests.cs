using System.Text.Json.Nodes;
using static HwSoundMix.Recording.Tests.Sessions;
using static HwSoundMix.Recording.Tests.Signals;

namespace HwSoundMix.Recording.Tests;

// 名前、フォルダ、リングバッファー、全体ミキサー、完了判定の部品ごとの確認。
[TestClass]
public sealed class RecordingPartsTests
{
    [TestMethod]
    [DataRow("Discord", "Discord")]
    [DataRow("会議アプリ 1", "会議アプリ 1")]
    [DataRow("a<b>c:d\"e/f\\g|h?i*j", "abcdefghij")]
    [DataRow("..\\..\\evil", "evil")]
    [DataRow("line\r\n\tbreak\u0000", "linebreak")]
    [DataRow("abc\u202Evaw", "abcvaw")]
    [DataRow(" . name . ", "name")]
    [DataRow("", "track")]
    [DataRow(" ../ ", "track")]
    [DataRow("\uD83D", "track")]
    [DataRow("CON", "_CON")]
    [DataRow("nul.txt", "_nul.txt")]
    [DataRow("Aux .log", "_Aux .log")]
    [DataRow("PRN", "_PRN")]
    [DataRow("com1", "_com1")]
    [DataRow("LPT9", "_LPT9")]
    [DataRow("COM10", "COM10")]
    [DataRow("CONSOLE", "CONSOLE")]
    public void NamesAreSanitized(string name, string expected) =>
        Assert.AreEqual(expected, RecordingNames.Sanitize(name));

    [TestMethod]
    public void LongNamesAreCutWithoutSplittingCharacters()
    {
        Assert.AreEqual(new string('a', 40), RecordingNames.Sanitize(new string('a', 300)));
        Assert.AreEqual(new string('a', 39), RecordingNames.Sanitize(new string('a', 39) + "\U0001F600z"));
        Assert.AreEqual(new string('a', 39), RecordingNames.Sanitize(new string('a', 39) + ". tail"));
    }

    [TestMethod]
    public void DuplicateNamesAreNumberedIgnoringCase()
    {
        RecordingTrackSpec App(string name) => new(RecordingTrackKind.App, name);
        CollectionAssert.AreEqual(
            new[] { "00_master.wav", "01_app_Game.wav", "02_app_game_2.wav", "03_app_Game_2_2.wav",
                "04_mic_Game.wav", "05_app_GAME_3.wav" },
            RecordingNames.BuildFileNames(
                [App("Game"), App("game"), App("Game_2"), new(RecordingTrackKind.Microphone, "Game"), App("GA/ME")]));
    }

    [TestMethod]
    public void UnsafeNamesCanBeRecordedInsideTheSessionFolder()
    {
        using var temp = new TempFolder();
        RecordingTrackSpec[] tracks = [.. Enumerable.Range(0, MixFormat.MaxSources)
            .Select(i => new RecordingTrackSpec(RecordingTrackKind.App, i % 2 == 0 ? "..\\../CON" : "NUL"))];
        using RecordingSessionCore session = Start(temp.FullPath, tracks: tracks);
        Assert.IsTrue(session.TryEnqueueBlock(0, new float[tracks.Length * Block]));
        Assert.AreEqual(RecordingStopOutcome.Succeeded, session.Stop(timeout: Watchdog).Outcome);
        Assert.HasCount(tracks.Length + 2, FileNames(session.SessionDirectory!));
        Assert.HasCount(1, Directory.GetFileSystemEntries(temp.FullPath));
        Assert.IsTrue(RecordingSessionInspector.IsCompleteSession(session.SessionDirectory!));
    }

    [TestMethod]
    public void InvalidOptionsAreRejectedBeforeAnythingIsCreated()
    {
        using var temp = new TempFolder();
        RecordingTrackSpec track = new(RecordingTrackKind.App, "a");
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Start(temp.FullPath, tracks: []));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => Start(temp.FullPath, tracks: [.. Enumerable.Repeat(track, 17)]));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => Start(temp.FullPath, tracks: [new((RecordingTrackKind)9, "a")]));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Start(temp.FullPath, capacity: 0));
        Assert.ThrowsExactly<ArgumentException>(() => Start(" "));
        Assert.ThrowsExactly<ArgumentException>(() => Start("relative"));
        Assert.IsEmpty(Directory.GetFileSystemEntries(temp.FullPath));
    }

    [TestMethod]
    public void SessionsInTheSameSecondGetNumberedFolders()
    {
        using var temp = new TempFolder();
        File.WriteAllText(Path.Combine(temp.FullPath, "20270102_030405_01"), "同名のファイルも避ける");
        var names = new List<string>();
        for (int i = 0; i < 3; i++)
        {
            using RecordingSessionCore session = Start(temp.FullPath);
            Assert.AreEqual(RecordingStopOutcome.Succeeded, session.Stop(timeout: Watchdog).Outcome);
            names.Add(Path.GetFileName(session.SessionDirectory!));
        }
        CollectionAssert.AreEqual(
            new[] { "20270102_030405", "20270102_030405_02", "20270102_030405_03" }, names);
    }

    // 確認してから作る方式では、同時に始めた複数が同じフォルダを自分のものと判断する。
    [TestMethod]
    public void OnlyOneCallerCreatesEachFolder()
    {
        using var temp = new TempFolder();
        const int callers = 8, rounds = 300;
        var created = new int[rounds];
        RunTogether(callers, (_, barrier) =>
        {
            for (int round = 0; round < rounds; round++)
            {
                Assert.IsTrue(barrier.SignalAndWait(Watchdog));
                if (RealRecordingFileSystem.Instance.TryCreateDirectory(Path.Combine(temp.FullPath, $"{round}")))
                    Interlocked.Increment(ref created[round]);
            }
        });
        Assert.IsTrue(created.All(n => n == 1), string.Join(",", created.Where(n => n != 1)));
    }

    [TestMethod]
    public void SessionsStartedTogetherDoNotShareFolders()
    {
        using var temp = new TempFolder();
        const int count = 16;
        var directories = new string?[count];
        RunTogether(count, (i, barrier) =>
        {
            Assert.IsTrue(barrier.SignalAndWait(Watchdog));
            using RecordingSessionCore session = Start(temp.FullPath);
            Assert.IsTrue(session.TryEnqueueBlock(i, new float[3 * Block]));
            RecordingStopReport report = session.Stop(timeout: Watchdog);
            Assert.AreEqual(RecordingStopOutcome.Succeeded, report.Outcome);
            Assert.AreEqual(i, report.Stats!.Value.StartBlock);
            directories[i] = session.SessionDirectory;
        });

        string[] expected = [.. Enumerable.Range(0, count)
            .Select(n => Path.Combine(temp.FullPath, n == 0 ? "20270102_030405" : $"20270102_030405_{n:D2}"))];
        CollectionAssert.AreEquivalent(expected, directories);
        CollectionAssert.AreEquivalent(expected, Directory.GetFileSystemEntries(temp.FullPath));
        Assert.IsTrue(expected.All(RecordingSessionInspector.IsCompleteSession));
    }

    [TestMethod]
    public void FolderCreationHandlesLongPathsAndNeverCreatesParents()
    {
        using var temp = new TempFolder();
        string parent = Directory.CreateDirectory(
            Path.Combine(temp.FullPath, new string('a', 120), new string('音', 60), new string('c', 120))).FullName;
        string path = Path.Combine(parent, "session");
        Assert.IsGreaterThan(300, path.Length);
        Assert.IsTrue(RealRecordingFileSystem.Instance.TryCreateDirectory(path));
        Assert.IsTrue(Directory.Exists(path));
        Assert.IsFalse(RealRecordingFileSystem.Instance.TryCreateDirectory(path));

        string missing = Path.Combine(temp.FullPath, "missing");
        Assert.ThrowsExactly<IOException>(
            () => RealRecordingFileSystem.Instance.TryCreateDirectory(Path.Combine(missing, "session")));
        Assert.IsFalse(Directory.Exists(missing));
    }

    private static void RunTogether(int count, Action<int, Barrier> body)
    {
        using var barrier = new Barrier(count);
        Task[] tasks = [.. Enumerable.Range(0, count).Select(i => Task.Factory.StartNew(() => body(i, barrier),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default))];
        Assert.IsTrue(Task.WaitAll(tasks, 2 * Watchdog), "並行処理が終わりません");
    }

    [TestMethod]
    public void RingBufferRejectsWhenFullAndKeepsOrderAcrossWrap()
    {
        var ring = new RecordingRingBuffer(capacity: 2, trackCount: 1);
        var block = new float[Block];
        for (int i = 0; i < 10; i += 2)
        {
            for (int k = 0; k < 2; k++)
            {
                Array.Fill(block, i + k);
                Assert.IsTrue(ring.TryWriteBlock(i + k, block));
            }
            Assert.IsFalse(ring.TryWriteBlock(99, block));
            Assert.AreEqual(2, ring.Count);
            for (int k = 0; k < 2; k++)
            {
                Assert.IsTrue(ring.TryPeek(out long index, out ReadOnlySpan<float> samples));
                Assert.AreEqual(i + k, index);
                Assert.IsFalse(samples.ContainsAnyExcept((float)(i + k)));
                ring.Advance();
            }
            Assert.IsFalse(ring.TryPeek(out _, out _));
        }
        Assert.IsFalse(ring.TryWriteBlock(0, new float[Block - 1]));
    }

    [TestMethod]
    public void RingBufferPublishesWholeBlocksBetweenThreads()
    {
        const int blocks = 200_000;
        var ring = new RecordingRingBuffer(capacity: 3, trackCount: 1);
        var deadline = new Deadline();
        var producer = new Thread(() =>
        {
            var block = new float[Block];
            for (int i = 0; i < blocks; i++)
            {
                Array.Fill(block, i);
                while (!ring.TryWriteBlock(i, block))
                {
                    if (deadline.Expired)
                        return;
                    Thread.Yield();
                }
            }
        }) { IsBackground = true };
        producer.Start();
        for (int i = 0; i < blocks;)
        {
            if (!ring.TryPeek(out long index, out ReadOnlySpan<float> samples))
            {
                if (deadline.Expired)
                    Assert.Fail($"ブロック{i}が届きません");
                Thread.Yield();
                continue;
            }
            if (index != i || samples.ContainsAnyExcept((float)i))
                Assert.Fail($"ブロック{i}が壊れています");
            ring.Advance();
            i++;
        }
        Assert.IsTrue(producer.Join(Watchdog));
    }

    // Mixerの出力は1ブロック遅れる。その分をずらすと、音量調整まで全サンプルが一致する。
    [TestMethod]
    public void MasterMatchesMixerOutputWithoutItsDelay()
    {
        const int sources = 5, blocks = 200;
        var random = new Random(18);
        var mixer = new Mixer(sources, 1);
        MixSettings settings = new(sources, 1);
        for (int s = 0; s < sources; s++)
            settings = settings.With(s, 0, new Route(true, 1f, false));
        mixer.Apply(settings);
        var expected = new float[Block];
        mixer.Process(new float[sources * Block], expected); // 経路を開くときのフェードを無音で済ませる

        var master = new RecordingMasterMixer(sources);
        var actual = new float[Block];
        var input = new float[sources * Block];
        for (int b = 0; b <= blocks; b++)
        {
            bool silent = b % 17 is 3 or 4 || b == blocks;
            float level = b == 0 ? 1f : random.NextSingle();
            for (int n = 0; n < input.Length; n++)
                input[n] = silent ? 0f : (random.NextSingle() * 2 - 1) * level;
            if (b == 50)
                (input[0], input[1], input[2]) = (float.NaN, float.PositiveInfinity, 100f);

            mixer.Process(input, expected);
            bool emitted = b == blocks ? master.TryDrain(actual)
                : silent ? master.PushSilence(actual) : master.Push(input, actual);
            Assert.AreEqual(b > 0, emitted);
            if (emitted && !actual.AsSpan().SequenceEqual(expected))
                Assert.Fail($"ブロック{b - 1}がMixerと違います");
        }
        Assert.IsFalse(master.TryDrain(actual));
    }

    [TestMethod]
    public void LoudSourcesAreReducedInMasterWithoutClipping()
    {
        using var temp = new TempFolder();
        const int count = 6, blocks = 100;
        RecordingTrackSpec[] tracks = [.. Enumerable.Range(0, count)
            .Select(i => new RecordingTrackSpec(RecordingTrackKind.App, $"App{i}"))];
        float[][] tones = [.. Enumerable.Range(0, count).Select(_ => Tone(500, 0.9f, blocks * Block))];
        using RecordingSessionCore session = Start(temp.FullPath, tracks: tracks);
        for (int b = 0; b < blocks; b++)
            Assert.IsTrue(session.TryEnqueueBlock(b, Pack(tones, b)));
        RecordingStopReport report = session.Stop(timeout: Watchdog);
        Assert.AreEqual(RecordingStopOutcome.Succeeded, report.Outcome);
        Assert.AreEqual(0, report.Stats!.Value.MasterClippedFrames);

        // 0.9×6＝5.4を、波形を変えずに最初のブロックから上限0.891まで下げる。
        short[] master = Wav.Read(Path.Combine(session.SessionDirectory!, "00_master.wav"));
        float[] reference = Tone(500, 0.891f, blocks * Block);
        for (int n = 0; n < master.Length; n++)
            if (Math.Abs(master[n] - reference[n] * 32_767f) > 1)
                Assert.Fail($"{n}番目：{master[n]}、期待値{reference[n] * 32_767f}");
        Assert.AreEqual(0.891, master.Max() / 32_767.0, 1e-4);

        // 音源別は下げない。
        CollectionAssert.AreEqual(ToInt16(tones[0]), Wav.Read(Path.Combine(session.SessionDirectory!, "01_app_App0.wav")));
    }

    [TestMethod]
    public void InspectorRejectsDamagedSessions()
    {
        using var temp = new TempFolder();
        string directory;
        using (RecordingSessionCore session = Start(temp.FullPath))
        {
            Assert.IsTrue(session.TryEnqueueBlock(0, new float[3 * Block]));
            Assert.AreEqual(RecordingStopOutcome.Succeeded, session.Stop(timeout: Watchdog).Outcome);
            directory = session.SessionDirectory!;
        }
        string stem = Path.Combine(directory, ThreeTrackFiles[1]);
        string marker = Path.Combine(directory, "session.complete.json");
        byte[] wav = File.ReadAllBytes(stem);
        string json = File.ReadAllText(marker);
        void AssertState(bool complete, string why) =>
            Assert.AreEqual(complete, RecordingSessionInspector.IsCompleteSession(directory), why);

        AssertState(true, "そのまま");
        File.WriteAllBytes(stem, wav[..^2]);
        AssertState(false, "途中で切れたWAV");
        File.WriteAllBytes(stem, [.. wav[..40], 0, 0, 0, 0, .. wav[44..]]);
        AssertState(false, "サイズ未確定のヘッダー");
        File.Delete(stem);
        AssertState(false, "WAVがない");
        File.WriteAllBytes(stem, wav);
        File.WriteAllBytes(stem + ".part", []);
        AssertState(false, "書きかけが残る");
        File.Delete(stem + ".part");
        AssertState(true, "元に戻した");

        foreach (string broken in new[]
        {
            "", "null", "{}", json[..^5],
            json.Replace("\"totalBlocks\": 1", "\"totalBlocks\": 2"),
            json.Replace(ThreeTrackFiles[1], "../" + Path.GetFileName(directory) + "/" + ThreeTrackFiles[1])
        })
        {
            Assert.AreNotEqual(json, broken);
            File.WriteAllText(marker, broken);
            AssertState(false, broken);
        }

        void AssertRejected(string why, Action<JsonObject> change)
        {
            JsonObject root = JsonNode.Parse(json)!.AsObject();
            change(root);
            File.WriteAllText(marker, root.ToJsonString());
            AssertState(false, why);
        }

        File.WriteAllText(marker, JsonNode.Parse(json)!.ToJsonString());
        AssertState(true, "変更せずに書き直しただけ");
        foreach (string property in JsonNode.Parse(json)!.AsObject().Select(p => p.Key))
            AssertRejected($"{property}がない", root => root.Remove(property));
        AssertRejected("形式が違う", root => root["sampleRate"] = 44_100);
        AssertRejected("filesがnull", root => root["files"] = null);
        AssertRejected("名前がnull", root => root["files"]![1] = null);
        File.WriteAllText(marker, json.Replace("\"version\": 1", "\"version\": 1, \"version\": 1"));
        AssertState(false, "項目の重複");

        // 参照先のWAVはすべて正しい形で置き、名前だけを理由に拒否することを確かめる。
        AssertRejected("同じファイルの重複", root => root["files"]![2] = ThreeTrackFiles[1]);
        AssertRejected("大文字小文字だけが違う重複", root => root["files"]![2] = ThreeTrackFiles[1].ToUpperInvariant());
        AssertRejected("全体が2つ", root => root["files"]![1] = ThreeTrackFiles[0]);
        AssertRejected("順序が違う", root =>
            (root["files"]![1], root["files"]![2]) = (ThreeTrackFiles[2], ThreeTrackFiles[1]));
        foreach (string name in new[] { "04_app_AppB.wav", "3_app_AppB.wav", "03_line_AppB.wav", "03_app_.wav", "AppB.wav", "03_app_AppB.txt" })
        {
            File.WriteAllBytes(Path.Combine(directory, name), wav);
            AssertRejected(name, root => root["files"]![3] = name);
        }
        File.Delete(marker);
        AssertState(false, "完了マーカーがない");
        Assert.IsFalse(RecordingSessionInspector.IsCompleteSession(Path.Combine(temp.FullPath, "none")));
    }
}
