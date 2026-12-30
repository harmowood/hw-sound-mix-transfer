namespace HwSoundMix.M3.Acceptance.Tests;

[TestClass]
public sealed class OutputRenderTests
{
    private sealed class Render(string scenario) : IRenderStream, IClock
    {
        public long Frequency => 1000;
        public long Now;
        public long GetTimestamp() => Now;
        public int LastWaitError => 0;
        public RenderStreamOpenRequest Request;
        public readonly List<long> Checks = [];
        public readonly List<int> Sizes = [];
        public readonly List<float> Audio = [];
        public readonly TransferPermit Parent = new();
        public Action? Feed;
        public int Gets, Releases, Closed, Step, Free = 721;
        public bool Invalid;
        private int owner;
        private readonly float[] buffer = new float[1442];
        public RenderOpResult Open(RenderStreamOpenRequest request)
        {
            Request = request;
            return scenario == "open" ? RenderOpResult.Fail(-1) : RenderOpResult.Ok;
        }
        public RenderOpResult GetState()
        {
            Checks.Add(Now);
            return scenario == "lost" && Now >= 100 ? RenderOpResult.Lost(-1) : RenderOpResult.Ok;
        }
        public RenderOpResult GetBufferSize(out int frames)
        {
            frames = scenario == "zero" ? 0 : 721;
            return RenderOpResult.Ok;
        }
        public RenderOpResult GetCurrentPadding(out int frames)
        {
            frames = scenario == "invalid" && Step > 0 ? 722 : 721 - Free;
            return RenderOpResult.Ok;
        }
        public RenderOpResult GetBuffer(int n, out Span<float> data)
        {
            data = buffer.AsSpan(0, n * 2);
            data.Fill(float.NaN);
            if (scenario == "get" && Step > 0) return RenderOpResult.Fail(-1);
            Invalid |= n != Free || n == 0 || owner != 0;
            owner = Environment.CurrentManagedThreadId;
            Gets++;
            if (scenario == "acquire" && Step > 0) Parent.Revoke();
            return RenderOpResult.Ok;
        }
        public RenderOpResult ReleaseBuffer(int n, bool silent)
        {
            Releases++;
            Invalid |= owner != Environment.CurrentManagedThreadId || (n != 0 && n != Free);
            owner = 0;
            Sizes.Add(n);
            bool zero = true;
            for (int i = 0; i < n; i++)
            {
                float x = buffer[2 * i];
                Invalid |= !float.IsFinite(x) || x != buffer[2 * i + 1];
                zero &= x == 0;
                if (Step > 0) Audio.Add(x);
            }
            Invalid |= n > 0 && zero != silent;
            if (Step > 0 && scenario == "during") Parent.Revoke();
            if (Step > 0 && scenario == "throw") throw new IOException();
            return Step > 0 && scenario == "release" ? RenderOpResult.Fail(-1) : RenderOpResult.Ok;
        }
        public RenderOpResult Start() => RenderOpResult.Ok;
        public RenderOpResult Stop() => RenderOpResult.Ok;
        public RenderOpResult Reset() => RenderOpResult.Ok;
        public RenderReleaseResult ReleaseAll()
        {
            Invalid |= owner != 0 || Parent.InFlight != 0;
            Closed++;
            return RenderReleaseResult.Confirmed;
        }
        public RenderWaitResult Wait(WaitHandle stop, int timeout)
        {
            Step++;
            if (Step == 1) Feed?.Invoke();
            if (scenario is "quiet" or "storm" or "lost")
            {
                Free = 0;
                Now += scenario == "storm" ? 1 : timeout;
                if (Step > 1100) return RenderWaitResult.Error;
                return scenario == "storm" ? RenderWaitResult.RenderEvent : RenderWaitResult.TimedOut;
            }
            if (scenario == "deadline")
            {
                Now = Step switch { 1 => 10, 2 => 1009, _ => 1010 };
                Free = Step == 2 ? 0 : 1;
                return Step > 3 ? RenderWaitResult.Error : RenderWaitResult.RenderEvent;
            }
            int[] sizes = [1, 0, 239, 480, 721];
            if (Step > sizes.Length) return RenderWaitResult.StopRequested;
            Free = sizes[Step - 1];
            return RenderWaitResult.RenderEvent;
        }
    }

    [TestMethod]
    [DataRow("normal")]
    [DataRow("open")]
    [DataRow("zero")]
    [DataRow("invalid")]
    [DataRow("get")]
    [DataRow("release")]
    [DataRow("throw")]
    [DataRow("acquire")]
    [DataRow("filled")]
    [DataRow("during")]
    [DataRow("quiet")]
    [DataRow("storm")]
    [DataRow("lost")]
    [DataRow("deadline")]
    public void Cond04_07_09_RenderContract(string scenario)
    {
        var fake = new Render(scenario);
        using var ear = new EarOutput("chosen", () => fake, fake);
        int session = ear.Queue.Start();
        float[] input = Enumerable.Range(1, 1920).Select(i => i / 2048f).ToArray();
        input[1] = float.NaN;
        input[2] = float.NegativeInfinity;
        input[3] = 2;
        fake.Feed = () => ear.Queue.Write(session, input);
        if (scenario == "filled") ear.OnAfterFillBeforePermit = fake.Parent.Revoke;
        var child = new TransferPermit(fake.Parent);
        Assert.IsTrue(fake.Parent.TryActivate() && child.TryActivate());
        ear.Start(child);
        RecoveryRig.Until(() => !ear.HasActiveWorker);
        Assert.AreEqual(new RenderStreamOpenRequest("chosen", 0, 0x88040000, 0, 0, 48000, 2, 32, 8, 384000), fake.Request);
        Assert.IsFalse(fake.Invalid);
        Assert.AreEqual(fake.Gets, fake.Releases);
        Assert.AreEqual(1, fake.Closed);
        Assert.AreEqual(0, child.InFlight);
        var expected = scenario switch
        {
            "normal" or "acquire" or "filled" or "during" => CaptureState.Stopped,
            "lost" => CaptureState.Lost,
            _ => CaptureState.Failed
        };
        Assert.AreEqual(expected, ear.Status.State);
        if (scenario == "normal")
        {
            CollectionAssert.AreEqual(new[] { 721, 1, 239, 480, 721 }, fake.Sizes);
            input[1] = input[2] = 0;
            input[3] = 1;
            CollectionAssert.AreEqual(input[..1441], fake.Audio);
        }
        if (scenario is "acquire" or "filled" or "during")
            CollectionAssert.AreEqual(new[] { 721, scenario == "during" ? 1 : 0 }, fake.Sizes);
        if (scenario is "storm" or "quiet")
            CollectionAssert.AreEqual(Enumerable.Range(1, 10).Select(i => i * 100L).ToArray(),
                fake.Checks.Where(t => t > 0).ToArray());
        if (scenario == "lost") Assert.AreEqual(100L, fake.Now);
        if (scenario == "deadline")
        {
            Assert.AreEqual(3, fake.Step);
            CollectionAssert.AreEqual(new[] { 721, 1 }, fake.Sizes);
        }
    }

    [TestMethod]
    [DataRow(-200)]
    [DataRow(0)]
    [DataRow(200)]
    public void Cond05_FifteenMinutes(int ppm)
    {
        var q = new AudioQueue();
        int session = q.Start();
        var reader = new OutputBlockReader();
        float[] block = new float[480], stereo = new float[962];
        long previous = 0, written = 0, gaps = 0, silent = 0;
        for (int tick = 1; tick <= 90000; tick++)
        {
            // A periodic nonzero counter, exactly representable in float.
            for (int i = 0; i < 480; i++) block[i] = (++written % 65536 + 1) / 65536f;
            q.Write(session, block);
            int frames = 480 + (int)(tick * 480L * ppm / 1000000 - (tick - 1) * 480L * ppm / 1000000);
            reader.FillStereo(q, stereo.AsSpan(0, frames * 2), out _);
            for (int i = 0; i < frames; i++)
            {
                long sample = (long)(stereo[2 * i] * 65536);
                if (sample == 0) { silent++; continue; }
                long delta = (sample - 1 - previous) & 65535;
                if (delta != 1 && (delta != 4321 || ppm >= 0)) Assert.Fail($"Unexpected step {delta}");
                gaps += delta - 1;
                previous += delta;
            }
        }
        Assert.AreEqual(q.Stats.DroppedFrames, gaps);
        Assert.AreEqual(ppm < 0, gaps > 0);
        Assert.AreEqual(ppm > 0, silent > 480);
        Assert.AreEqual(43200000L + ppm * 432L / 10, previous - gaps + silent);
    }

    [TestMethod]
    [DataRow(99)]
    [DataRow(100)]
    public void Cond05_12_GapAndSteadyState(int ms)
    {
        var q = new AudioQueue();
        int session = q.Start();
        var reader = new OutputBlockReader();
        reader.Reset(0);
        float[] block = Enumerable.Repeat(.5f, 480).ToArray(), stereo = new float[960];
        q.Write(session, block);
        q.Write(session, block);
        reader.FillStereo(q, stereo.AsSpan(0, 2), out _);
        Assert.AreEqual(ms == 100, reader.CheckRefillGap(q, ms, 1000));
        reader.FillStereo(q, stereo, out _);
        Assert.IsTrue(stereo.All(x => x == (ms == 100 ? 0 : .5f)));
        void Pump()
        {
            q.Write(session, block);
            reader.FillStereo(q, stereo, out _);
        }
        for (int i = 0; i < 100; i++) Pump();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) Pump();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.AreEqual(0L, bytes);
    }
}
