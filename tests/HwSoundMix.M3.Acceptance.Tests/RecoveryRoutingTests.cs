namespace HwSoundMix.M3.Acceptance.Tests;

[TestClass]
public sealed class RecoveryRoutingTests
{
    [TestMethod]
    public void RepeatedFullStopsReleaseOutputSlots()
    {
        using var r = new RecoveryRig();
        r.Table();
        for (int cycle = 0; cycle <= MixFormat.MaxOutputs + 1; cycle++)
        {
            if (cycle > 0)
            {
                r.Ui.StopAll();
                r.Idle();
                Assert.AreEqual(AppMode.Stopped, r.S.Mode, $"Stop {cycle}: {r.S.ErrorMessage}");
            }

            r.Ui.StartSend();
            r.Idle();
            Assert.AreEqual(AppMode.Sending, r.S.Mode, $"Start {cycle}: {r.S.ErrorMessage}");
            r.Sound("v1", .25f);
            r.Sound("v2", .25f);
            r.Sound("e1", -.125f);
            Assert.IsNull(r.S.ErrorMessage, $"Start {cycle}");
        }
    }

    [TestMethod]
    [DataRow(ListeningKind.None)]
    [DataRow(ListeningKind.Cell)]
    [DataRow(ListeningKind.Destination)]
    public void EarMuteAgainstUnchangedMix(ListeningKind listen)
    {
        using var actual = new RecoveryRig();
        using var reference = new RecoveryRig();
        foreach (var r in new[] { actual, reference })
        {
            r.Table();
            r.Start();
            if (listen == ListeningKind.Cell) Ok(r.Ui.ToggleListenCell(r.A, r.V));
            if (listen == ListeningKind.Destination) Ok(r.Ui.ToggleListenDestination(r.V));
            r.Record();
        }
        float ear = listen == ListeningKind.None ? -.125f : .25f;
        foreach (bool muted in new[] { false, true, false })
        {
            actual.Ui.SetColumnMute(actual.E, muted);
            actual.Idle();
            for (int i = 0; i < 7; i++)
            {
                actual.Tick();
                reference.Tick();
                foreach (string id in new[] { "v1", "v2" })
                {
                    var block = actual[id].Read();
                    CollectionAssert.AreEqual(reference[id].Read(), block);
                    if (i >= 4) Level(block, .25f);
                }
                var heard = actual["e1"].Read();
                var baseline = reference["e1"].Read();
                if (i >= 4)
                {
                    Level(baseline, ear);
                    Level(heard, muted ? 0 : ear);
                }
                actual["rec"].Record(i / 32f);
                reference["rec"].Record(i / 32f);
            }
        }
        var recorded = actual["rec"].Delivered.ToArray();
        var expected = reference["rec"].Delivered.ToArray();
        Assert.AreEqual(66, recorded.Length);
        for (int i = 0; i < recorded.Length; i++) CollectionAssert.AreEqual(expected[i], recorded[i]);
    }

    [TestMethod]
    public void RecordingOnlyWaitsForLastTrack()
    {
        using var r = new RecoveryRig();
        r.Table();
        r.Start();
        r.Sound("v1", .25f);
        r.Sound("e1", -.125f);
        var old = r.Record();
        var hold = r.Hold("finish:2");
        r.Ui.StopRecording();
        hold.Wait();
        Assert.IsNull(r.Result(old));
        for (int i = 0; i < 6; i++)
        {
            old.Record(.5f);
            r.Tick();
            Level(r["v1"].Read(), .25f);
            Level(r["e1"].Read(), -.125f);
        }
        CollectionAssert.AreEqual(new[] { 1, 1, 1 }, old.Accepted);
        hold.Release();
        r.Idle();
        Assert.AreEqual(StopOutcome.Succeeded, r.Result(old));
        var next = r.Record(.0625f);
        old.Record(.5f);
        Assert.AreEqual(3, old.Delivered.Count);
        int track = 0;
        foreach (var data in next.Delivered) Level(data, ++track * .0625f);
        Assert.AreEqual(3, track);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void PendingRestartHonorsLastEdits(bool cancel)
    {
        using var r = new RecoveryRig();
        r.Table();
        r.Ui.SetCellMute(r.B, r.V, false);
        r.Start();
        r.Sound("v1", .125f);
        var old = r.Parts.ToArray();
        var hold = r.Hold("stop:v1");
        r.Ui.SetRowMute(r.A, true);
        r.Ui.RemoveSource(r.B);
        r.Ui.StopAll();
        hold.Wait();
        r.Ui.StartSend();
        if (cancel) r.Ui.StopAll();
        foreach (var p in old.Where(p => p.Input)) p.Feed(.5f);
        Assert.AreEqual(old.Length, r.Parts.Count);
        hold.Release();
        r.Idle();
        Assert.AreEqual(1, r.S.Sources.Count);
        Assert.IsTrue(r.S.Sources[0].RowMuted);
        Assert.AreEqual(cancel ? AppMode.Stopped : AppMode.Sending, r.S.Mode);
        if (cancel)
        {
            Assert.AreEqual(old.Length, r.Parts.Count);
            return;
        }
        Assert.AreEqual(1, r.Creates("m2"));
        Assert.AreEqual(2, r.Creates("v1"));
        for (int i = 0; i < 6; i++)
        {
            r.Tick(.0625f);
            foreach (string id in new[] { "v1", "v2", "e1" }) Level(r[id].Read(), 0);
        }
        r.Ui.SetRowMute(r.A, false);
        r.Idle();
        for (int i = 0; i < 6; i++)
        {
            r.Tick(.0625f);
            var block = r["v1"].Read();
            // One held mix block and one queued block precede the M2 linear gain change.
            if (i != 2) Level(block, i < 2 ? 0 : .0625f);
            else for (int n = 0; n < block.Length; n++)
                Assert.AreEqual(.0625f * (n + 1) / 480, block[n], 1e-7f);
        }
    }
}
