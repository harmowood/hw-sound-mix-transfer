using System.Runtime.InteropServices;

namespace HwSoundMix.M3.Acceptance.Tests;

[TestClass]
public sealed class ListeningTests
{
    [TestMethod]
    [DataRow(.25f)]
    [DataRow(4f)]
    public void ListenAgainstIndependentEngine(float loud)
    {
        using var b = new Bench();
        b.Table();
        b.Start();
        var clock = new BlockTimer();
        using var reference = new MixEngine(() => clock);
        var a = new Port("A", true, null);
        var other = new Port("B", true, null);
        var ear = new Port("monitor", false, null);
        var send = new Port("send", false, null);
        a.Start();
        other.Start();
        var first = reference.AddSource(a.Queue);
        var second = reference.AddSource(other.Queue);
        var monitor = reference.AddOutput(ear.Queue);
        var peer = reference.AddOutput(send.Queue);
        reference.Start();
        clock.Ready();
        ear.Queue.Flush();
        send.Queue.Flush();

        // The reference has no listening feature. Give it only the routes specified
        // by each step, independently of the controller snapshot.
        void Routes(OutputId id, float x, float y) => reference.SetRoutes(id,
            [(first, new Route(x != 0, x == 0 ? 1 : x, false)),
             (second, new Route(y != 0, y == 0 ? 1 : y, false))]);

        void Compare(float x, float y, float peerX, float peerY, bool switchOnly = false)
        {
            b.Idle();
            Routes(monitor, x, y);
            Routes(peer, peerX, peerY);
            int plans = b.Plans;
            for (int i = 0; i < 7; i++)
            {
                a.Feed(loud);
                other.Feed(-.125f);
                clock.Tick();
                b.Tick(loud);
                var actual = b["e1"].Read();
                var expected = ear.Read();
                Assert.IsTrue(actual.AsSpan().SequenceEqual(expected), $"ear {x}/{y}, tick {i}");
                var sent = b["v1"].Read();
                Assert.IsTrue(MemoryMarshal.AsBytes(sent.AsSpan()).SequenceEqual(
                    MemoryMarshal.AsBytes(send.Read().AsSpan())), $"virtual mic, tick {i}");
                // The reader trails the mixer by one block (960-frame prebuffer).
                if (i < 3) continue;
                if (x == 0 && y == 0) Level(actual, 0);
                if (x == 0 && y != 0) Assert.IsTrue(actual.All(v => v < 0));
                if (y == 0 && x != 0) Assert.IsTrue(actual.All(v => v > 0));
            }
            if (switchOnly) Assert.AreEqual(1, b.Plans - plans);
        }

        b.Ui.ToggleCellMute(b.B, b.E);
        b.Ui.ToggleCellMute(b.B, b.V);
        Compare(0, 1, 0, 1);
        Ok(b.Ui.ToggleListenCell(b.A, b.V));
        Compare(1, 0, 0, 1, true);
        if (loud > 1)
        {
            b.Ui.Poll();
            Assert.IsTrue(b.S.Destinations.Single(d => d.Id == b.E).Meter.IsAutoReducing);
        }
        Ok(b.Ui.ToggleListenDestination(b.V));
        Compare(0, 1, 0, 1, true);
        b.Ui.SetCellVolume(b.B, b.V, 50);
        Compare(0, .5f, 0, .5f);
        b.Ui.ToggleRowMute(b.B);
        Compare(0, 0, 0, 0);
        b.Ui.ToggleRowMute(b.B);
        b.Ui.ToggleColumnMute(b.V);
        Compare(0, 0, 0, 0);
        b.Ui.ToggleColumnMute(b.V);
        b.Ui.ToggleCellMute(b.B, b.V);
        Compare(0, 0, 0, 0);
        Ok(b.Ui.ToggleListenCell(b.B, b.V));
        Compare(0, .5f, 0, 0, true);
        b.Ui.ToggleRowMute(b.B);
        b.Ui.ToggleColumnMute(b.V);
        b.Ui.SetCellVolume(b.B, b.V, 150);
        Compare(0, 1.5f, 0, 0);
        b.Ui.ToggleColumnMute(b.E);
        Compare(0, 0, 0, 0);
        b.Ui.ToggleColumnMute(b.E);
        b.Ui.ToggleRowMute(b.B);
        Ok(b.Ui.ToggleListenCell(b.B, b.V));
        Compare(0, 1, 0, 0);
        Assert.AreEqual(ListeningKind.None, b.S.Listening.Kind);
    }

    [TestMethod]
    [DataRow("remove source")]
    [DataRow("remove destination")]
    [DataRow("remove ear")]
    [DataRow("lose source")]
    [DataRow("lose destination")]
    [DataRow("lose ear")]
    [DataRow("stop")]
    [DataRow("load")]
    public async Task EndListening(string action)
    {
        using var b = new Bench();
        b.Table();
        Assert.IsFalse(b.Ui.ToggleListenCell(b.A, b.V).Succeeded);
        Assert.IsFalse(b.S.Cells[(b.A, b.V)].CanListen);
        b.Start();
        if (action.EndsWith("destination")) Ok(b.Ui.ToggleListenDestination(b.V));
        else Ok(b.Ui.ToggleListenCell(b.A, b.V));
        b.Idle();
        Assert.AreNotEqual(ListeningKind.None, b.S.Listening.Kind);
        await b.Ui.SavePresetAsync("during");
        switch (action)
        {
            case "remove source": b.Ui.RemoveSource(b.A); break;
            case "remove destination": b.Ui.RemoveDestination(b.V); break;
            case "remove ear": b.Ui.RemoveDestination(b.E); break;
            case "lose source": b["m1"].State = CaptureState.Lost; break;
            case "lose destination": b["v1"].State = CaptureState.Lost; break;
            case "lose ear": b["e1"].State = CaptureState.Lost; break;
            case "stop": b.Ui.StopAll(); break;
            case "load": await b.Ui.LoadPresetAsync("during"); break;
        }
        if (action.StartsWith("lose")) b.Ui.Poll();
        b.Idle();
        Assert.AreEqual(ListeningKind.None, b.S.Listening.Kind);
        b.Ui.StopAll();
        b.Idle();
        b.Start();
        Assert.AreEqual(ListeningKind.None, b.S.Listening.Kind);
        if (action.EndsWith("ear"))
        {
            Assert.IsFalse(b.Ui.ToggleListenDestination(b.V).Succeeded);
            Assert.IsFalse(b.S.Cells[(b.A, b.V)].CanListen);
            Assert.IsFalse(string.IsNullOrEmpty(b.S.Cells[(b.A, b.V)].ListenDisabledReason));
        }
    }
}
