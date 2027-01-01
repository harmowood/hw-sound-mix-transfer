using System.Collections.Concurrent;
using static HwSoundMix.M4.Acceptance.Tests.FiveAppsRig;
using static HwSoundMix.M4.Acceptance.Tests.Signals;

namespace HwSoundMix.M4.Acceptance.Tests;

// docs/specs/m4-five-apps.md の「機器を使わない確認条件」1〜5。
[TestClass]
public sealed class FiveAppsTests
{
    private const float PeakLimit = 0.891f;

    [TestMethod]
    public void Cond01_MixMinusContainsOnlySelectedSources()
    {
        const int unselected = AppCount + 1;
        var full = RunTones([]);
        for (int o = 0; o < OutputIds.Length; o++)
        {
            string id = OutputIds[o];
            ReadOnlySpan<float> second = full[id].AsSpan(DelayFrames, MixFormat.SampleRate);
            for (int s = 0; s < Hz.Length; s++)
                Assert.AreEqual(Selected(s, o) ? Amplitude : 0, AmplitudeAt(second, Hz[s]), 1e-5,
                    $"{id}の{Hz[s]} Hz");

            // 送らない音源を無音に置き換えても、全サンプルが変わらない。
            int[] excluded = [.. Enumerable.Range(0, Hz.Length).Where(s => !Selected(s, o))];
            CollectionAssert.AreEqual(o < AppCount ? new[] { o + 1, unselected } : [unselected], excluded);
            AssertIdentical(RunTones(excluded)[id], full[id], id);
        }
    }

    private static Dictionary<string, float[]> RunTones(int[] silenced)
    {
        using var rig = new FiveAppsRig();
        rig.Table(withUnselected: true);
        for (int s = 0; s < SourceIds.Length; s++)
            rig.Waves[SourceIds[s]] = silenced.Contains(s) ? Silence : Tones[s];
        rig.Start();
        Assert.IsFalse(rig.S.Cells.Values.Any(c => c.HasSelfLoopbackWarning));
        rig.Pump(MixFormat.SampleRate / MixFormat.BlockFrames + 2);
        rig.Poll();

        // 未選択の音源も取得は続けている。届かないのは経路で除いたため。
        var snapshot = rig.S;
        Assert.HasCount(Hz.Length, snapshot.Sources);
        for (int s = 0; s < SourceIds.Length; s++)
        {
            Assert.AreEqual(CaptureState.Running, snapshot.Sources[s].RuntimeState);
            Assert.AreEqual(silenced.Contains(s), snapshot.Sources[s].Meter.DisplayDb == "無音", SourceIds[s]);
        }
        AssertNoGaps(rig);
        return OutputIds.ToDictionary(id => id, rig.Recorded);
    }

    [TestMethod]
    public void Cond02_SimultaneousSpeechStaysWithinPeakLimit()
    {
        using var rig = Loud(autoReduce: true);
        float[] tone = rig.Waves[MicId];
        foreach (string id in OutputIds)
        {
            float[] samples = rig.Recorded(id);
            Assert.IsTrue(samples.All(float.IsFinite), id);
            Assert.AreEqual(0, samples.Count(x => MathF.Abs(x) > PeakLimit), id);
            Assert.AreEqual(PeakLimit, samples.Max(MathF.Abs), 1e-5f, id);
            OutputStats stats = rig.Stats(id);
            Assert.AreEqual(0L, stats.ClippedFrames, id);
            Assert.IsLessThan(1f, stats.Reduction, id);

            // 波形の頭を切らず、全体を同じ割合で下げている。
            for (int n = samples.Length - MixFormat.BlockFrames; n < samples.Length; n++)
                Assert.AreEqual(tone[(n - DelayFrames) % tone.Length] / 0.8f * PeakLimit, samples[n], 1e-4f, id);

            MeterSnapshot meter = rig.Destination(id).Meter;
            Assert.IsTrue(meter.IsAutoReducing, id);
            Assert.IsFalse(meter.IsClipping, id);
        }
        AssertNoGaps(rig);
    }

    [TestMethod]
    public void Cond02_WithoutAutoReduceClipsAndShowsWarning()
    {
        using var rig = Loud(autoReduce: false);
        foreach (string id in OutputIds)
        {
            float[] samples = rig.Recorded(id);
            Assert.IsTrue(samples.All(float.IsFinite), id);
            Assert.AreEqual(1f, samples.Max(MathF.Abs), id);
            Assert.IsGreaterThan(0, samples.Count(x => MathF.Abs(x) == 1f), id);
            OutputStats stats = rig.Stats(id);
            Assert.IsGreaterThan(0L, stats.ClippedFrames, id);
            Assert.AreEqual(1f, stats.Reduction, id);

            MeterSnapshot meter = rig.Destination(id).Meter;
            Assert.IsTrue(meter.IsClipping, id);
            Assert.IsFalse(meter.IsAutoReducing, id);
        }
        AssertNoGaps(rig);
    }

    private static FiveAppsRig Loud(bool autoReduce)
    {
        var rig = new FiveAppsRig();
        rig.Table();
        rig.Ui.SetAutoReduce(autoReduce);
        float[] tone = Tone(500, 0.8f);
        foreach (string id in SourceIds) rig.Waves[id] = tone;
        rig.Start();
        Assert.IsTrue(rig.S.Cells.Values.All(c => c.VolumePercent == 100));
        rig.Pump(100);
        rig.Poll();
        return rig;
    }

    [TestMethod]
    public void Cond03_StagedLossStopsOnlyTheLostRow()
    {
        const int first = 2, second = 4;
        using var rig = new FiveAppsRig();
        rig.Table();
        UseTones(rig);
        rig.Start();
        rig.Pump(20);
        rig.Poll();
        int ports = rig.Ports.Count;
        Assert.AreEqual(12, ports);
        var fed = new Dictionary<int, int>();

        // 段階1：同名の別プロセスが候補に現れても、選び直すまでつながない。
        PlayingApp replacement = Voice(first) with { Key = new(Voice(first).Key.ProcessId + 100, Voice(first).Key.StartTime + 1) };
        Lose(first, [.. rig.Apps.Where(a => a.Key != Voice(first).Key), replacement]);
        rig.Ui.OpenReselectSourceOverlay(rig.Source(AppId(first)).Id);
        rig.Ui.WaitForIdleTasksAsync().Wait(Watchdog);
        var candidate = rig.S.Overlay.Candidates.Single(c => c.AppKey == replacement.Key);
        Assert.AreEqual(Voice(first).Name, candidate.AppExeName);
        Assert.IsTrue(candidate.CanSelect);
        rig.Ui.CloseOverlay();
        Continue();

        // 段階2：別のアプリが終了し、候補からも消える。
        Lose(second, [.. rig.Apps.Where(a => a.Key != Voice(second).Key)]);
        Continue();

        void Lose(int app, PlayingApp[] apps)
        {
            Port lost = rig[AppId(app)];
            var hold = new StopHold();
            lost.Hold = hold;
            try
            {
                rig.Apps = apps;
                lost.State = CaptureState.Lost;
                fed[app] = lost.Fed;

                // 画面が気づく前も合成は進み続ける。
                rig.Pump(3);
                rig.Poll();

                // 取り外しを停止処理の途中で止めたまま、合成を進める。
                hold.AwaitEntered();
                rig.Pump(10);
                Assert.AreEqual((1, 0), (lost.Stops, lost.Disposals), "取り外しが先に終わっています");
                for (int o = 0; o < OutputIds.Length; o++) AssertContinuous(rig, o, fed);
            }
            finally
            {
                hold.Release();
            }
            rig.Idle();
        }

        void Continue()
        {
            for (int i = 0; i < 10; i++)
            {
                rig.Pump(5);
                rig.Poll();
            }
            rig.Idle();

            var snapshot = rig.S;
            Assert.AreEqual(AppMode.Sending, snapshot.Mode);
            for (int s = 0; s <= AppCount; s++)
            {
                bool lost = fed.ContainsKey(s);
                SourceSnapshot row = snapshot.Sources[s];
                Assert.AreEqual(SourceIds[s], IdOf(row));
                Assert.AreEqual(lost ? CaptureState.Lost : CaptureState.Running, row.RuntimeState, SourceIds[s]);
                Assert.AreEqual(lost, row.NeedsReselect, SourceIds[s]);
                Assert.AreEqual(lost ? 1 : 0, rig[SourceIds[s]].Stops, SourceIds[s]);
                Assert.AreEqual(lost ? 1 : 0, rig[SourceIds[s]].Disposals, SourceIds[s]);
            }
            Assert.IsTrue(snapshot.Destinations.All(d => d.RuntimeState == CaptureState.Running));
            Assert.IsTrue(rig.Outputs.All(p => p.Stops == 0));
            Assert.AreEqual(ports, rig.Ports.Count, "自動で再接続しています");
            for (int o = 0; o < OutputIds.Length; o++) AssertContinuous(rig, o, fed);
            AssertNoGaps(rig, fed.Keys);
        }
    }

    [TestMethod]
    public void Cond04_ThousandBlocksWithoutAllocationThenStopOnce()
    {
        const int blocks = 1_000, perPoll = 5;
        using var rig = new FiveAppsRig();
        rig.Table();
        UseTones(rig);
        rig.Start();
        for (int i = 0; i < 20; i++)
        {
            rig.Pump(perPoll);
            rig.Poll();
        }

        long allocated = rig.Timer.Allocated;
        long processed = rig.Engine.Status.Blocks;
        for (int i = 0; i < blocks / perPoll; i++)
        {
            rig.Pump(perPoll);
            rig.Poll();
        }
        Assert.AreEqual(0L, rig.Timer.Allocated - allocated, "合成スレッドの割り当て（バイト）");

        EngineStatus status = rig.Engine.Status;
        Assert.AreEqual(blocks, status.Blocks - processed);
        Assert.AreEqual(0L, status.SkippedBlocks);
        Assert.AreEqual(EngineState.Running, status.State);
        AssertNoGaps(rig);
        for (int o = 0; o < OutputIds.Length; o++) AssertContinuous(rig, o);

        Assert.AreEqual(6, rig.Inputs.Count());
        Assert.AreEqual(6, rig.Outputs.Count());
        Assert.IsTrue(rig.Ports.All(p => (p.Starts, p.Stops, p.Disposals) == (1, 0, 0)));
        rig.Ui.StopAll();
        rig.Idle();
        Assert.AreEqual(AppMode.Stopped, rig.S.Mode);
        AssertStoppedOnce();
        Assert.AreEqual(EngineState.Stopped, rig.Engine.Status.State);

        // エンジン本体は次の開始に備えて残り、アプリの終了時に破棄される。
        // 状態は破棄後も読めるので、破棄後に例外となる設定の取得で見分ける。
        Assert.IsTrue(rig.Engine.AutoReduce);
        rig.Ui.Dispose();
        AssertStoppedOnce();
        Assert.ThrowsExactly<ObjectDisposedException>(() => rig.Engine.AutoReduce);

        void AssertStoppedOnce()
        {
            foreach (Port port in rig.Ports)
                Assert.AreEqual((1, 1, 1), (port.Starts, port.Stops, port.Disposals), port.Id);
            Assert.AreEqual((1, 1), (rig.Timer.Stops, rig.Timer.Disposals));
            Assert.IsTrue(rig.Timer.Worker!.Join(Watchdog));
        }
    }

    [TestMethod]
    public async Task Cond05_PresetRestoresDevicesAndKeepsTable()
    {
        var files = new ConcurrentDictionary<string, string>();
        using (var saved = new FiveAppsRig(files))
        {
            saved.Table();
            saved.Ui.SetAutoReduce(false);
            var table = saved.S;
            for (int s = 0; s < table.Sources.Count; s++)
            {
                saved.Ui.SetRowMute(table.Sources[s].Id, s % 3 == 1);
                for (int d = 0; d < table.Destinations.Count; d++)
                {
                    saved.Ui.SetCellVolume(table.Sources[s].Id, table.Destinations[d].Id, Volume(s, d));
                    saved.Ui.SetCellMute(table.Sources[s].Id, table.Destinations[d].Id, Muted(s, d));
                }
            }
            for (int d = 0; d < table.Destinations.Count; d++)
                saved.Ui.SetColumnMute(table.Destinations[d].Id, d % 4 == 1);
            await saved.Ui.SavePresetAsync("five").WaitAsync(Watchdog);
        }

        // 保存時と順番を変え、名前だけが同じ別の機器も混ぜる。
        using var rig = new FiveAppsRig(files);
        rig.Mics = [Mic(2) with { Name = Mic(1).Name }, Mic(1)];
        rig.Virtuals = [new("v9", Virtual(1).Name, DestinationKind.VirtualMic, false), .. rig.Virtuals.Reverse()];
        rig.Ears = [Ear(2) with { Name = Ear(1).Name }, Ear(1)];
        await rig.Ui.LoadPresetAsync("five").WaitAsync(Watchdog);
        rig.Idle();

        var loaded = rig.S;
        Assert.AreEqual("five", loaded.PresetName);
        Assert.IsFalse(loaded.AutoReduce);
        Assert.AreEqual(AppMode.Stopped, loaded.Mode);
        Assert.IsEmpty(rig.Ports);

        // モニター出力は先頭の列に固定し、仮想マイクはその後ろに保存順で並ぶ。
        CollectionAssert.AreEqual(new[] { EarId, "v1", "v2", "v3", "v4", "v5" },
            loaded.Destinations.Select(d => d.Target.DeviceId).ToArray());
        Assert.HasCount(AppCount + 1, loaded.Sources);
        Assert.AreEqual(MicId, loaded.Sources[0].Target.MicrophoneId);
        for (int s = 1; s <= AppCount; s++)
        {
            SourceTarget target = loaded.Sources[s].Target;
            Assert.AreEqual((SourceKind.App, false, Voice(s).Name), (target.Kind, target.IsAssigned, target.AppExeName));
            Assert.IsTrue(loaded.Sources[s].NeedsReselect);
        }

        Assert.HasCount(36, loaded.Cells);
        for (int d = 0; d < loaded.Destinations.Count; d++)
        {
            Assert.AreEqual(d % 4 == 1, loaded.Destinations[d].ColumnMuted);
            Assert.AreEqual(d == 0 ? null : loaded.Sources[d].Id, loaded.Destinations[d].TargetAppSourceId);
            for (int s = 0; s < loaded.Sources.Count; s++)
            {
                CellSnapshot cell = loaded.Cells[(loaded.Sources[s].Id, loaded.Destinations[d].Id)];
                Assert.AreEqual((Volume(s, d), Muted(s, d)), (cell.VolumePercent, cell.CellMuted), $"行{s}、列{d}");
            }
        }
        for (int s = 0; s < loaded.Sources.Count; s++) Assert.AreEqual(s % 3 == 1, loaded.Sources[s].RowMuted);

        // 同名のアプリが動いていても、マイクと保存した6出力だけを開く。
        rig.Start();
        CollectionAssert.AreEquivalent(new[] { MicId }.Concat(OutputIds).ToArray(), rig.Ports.Select(p => p.Id).ToArray());

        // 36マスをすべて違う音量にし、行と列の取り違えを見分ける。
        static int Volume(int s, int d) => 5 * (1 + 6 * s + d);
        static bool Muted(int s, int d) => (s + 2 * d) % 3 == 0;
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Cond05_AmbiguousOrMissingDevicesStayUnassigned(bool duplicated)
    {
        var files = new ConcurrentDictionary<string, string>();
        using (var saved = new FiveAppsRig(files))
        {
            saved.Table();
            await saved.Ui.SavePresetAsync("five").WaitAsync(Watchdog);
        }

        // 同じIDが2件ある場合と、名前だけが同じ別のIDしかない場合。
        using var rig = new FiveAppsRig(files);
        rig.Mics = duplicated ? [Mic(1), Mic(1)] : [Mic(1) with { Id = "other-m1" }];
        rig.Virtuals = Replace(rig.Virtuals);
        rig.Ears = Replace(rig.Ears);
        await rig.Ui.LoadPresetAsync("five").WaitAsync(Watchdog);
        rig.Idle();

        var loaded = rig.S;
        Assert.HasCount(AppCount + 1, loaded.Sources);
        Assert.IsTrue(loaded.Sources.All(s => !s.Target.IsAssigned));
        Assert.AreEqual(MicId, loaded.Sources[0].Target.SavedMicrophoneId);
        Assert.IsTrue(loaded.Destinations.All(d => !d.Target.IsAssigned));
        CollectionAssert.AreEqual(new[] { EarId, "v1", "v2", "v3", "v4", "v5" },
            loaded.Destinations.Select(d => d.Target.SavedDeviceId).ToArray());

        rig.Start();
        Assert.IsEmpty(rig.Ports);

        OutputDeviceInfo[] Replace(OutputDeviceInfo[] devices) => duplicated
            ? [.. devices, .. devices]
            : [.. devices.Select(d => d with { Id = "other-" + d.Id })];
    }

    private static void UseTones(FiveAppsRig rig)
    {
        for (int s = 0; s <= AppCount; s++) rig.Waves[SourceIds[s]] = Tones[s];
    }

    private static void AssertNoGaps(FiveAppsRig rig, IReadOnlyCollection<int>? lost = null)
    {
        foreach (Port port in rig.Ports)
        {
            if (lost?.Any(s => SourceIds[s] == port.Id) == true) continue;
            QueueStats stats = port.Queue.Stats;
            Assert.AreEqual((0L, 0L), (stats.SilenceFrames, stats.DroppedFrames), port.Id);
        }
    }
}
