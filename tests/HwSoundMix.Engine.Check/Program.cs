using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using HwSoundMix.Capture;
using HwSoundMix.Capture.Check;
using HwSoundMix.Mixing;

namespace HwSoundMix.Engine.Check;

internal static unsafe partial class Program
{
    private const int SampleRate = MixFormat.SampleRate;
    private const int BlockFrames = MixFormat.BlockFrames;
    private static readonly double[] Frequencies = [500, 700, 1_100, 1_700];

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWaitableTimerExW(nint timerAttributes, string? timerName, uint flags, uint desiredAccess);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWaitableTimerEx(
        nint timer,
        ref long dueTime,
        int period,
        nint completionRoutine,
        nint argToCompletionRoutine,
        nint wakeContext,
        uint tolerableDelay);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint WaitForSingleObject(nint handle, uint milliseconds);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    [LibraryImport("avrt.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);

    [LibraryImport("avrt.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AvRevertMmThreadCharacteristics(nint avrtHandle);

    public static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("HwSoundMix.Engine.Check requires Windows.");
            return 2;
        }

        if (args.Length >= 2 && args[0] == "--worker")
            return RunWorker(double.Parse(args[1], CultureInfo.InvariantCulture));

        return RunChecks();
    }

    private static int RunWorker(double freqHz)
    {
        using var player = new TonePlayer(freqHz);
        player.Start();
        Console.WriteLine("READY");
        Console.Out.Flush();

        string? line;
        while ((line = Console.ReadLine()) is not null)
        {
            if (line.Equals("EXIT", StringComparison.OrdinalIgnoreCase))
                break;
        }

        return 0;
    }

    private static int RunChecks()
    {
        if (!CaptureSources.SupportsApps)
        {
            Console.Error.WriteLine("SupportsApps is false on this OS.");
            return 2;
        }

        var totalSw = Stopwatch.StartNew();
        bool allPassed = true;

        void Record(int id, bool pass, string detail)
        {
            allPassed &= pass;
            Console.WriteLine($"[{(pass ? "PASS" : "FAIL")}] #{id}: {detail}");
        }

        // #15 and #16 share 4 tone workers (A=500, B=700, Self=1100, 4th=1700)
        using (var wA = SpawnWorker(500))
        using (var wB = SpawnWorker(700))
        using (var wSelf = SpawnWorker(1_100))
        using (var w4th = SpawnWorker(1_700))
        using (var capA = AudioCapture.ForApp(wA.Key))
        using (var capB = AudioCapture.ForApp(wB.Key))
        using (var capSelf = AudioCapture.ForApp(wSelf.Key))
        using (var cap4th = AudioCapture.ForApp(w4th.Key))
        using (var engine = new MixEngine())
        using (var outA = new FakeOutput())
        using (var outB = new FakeOutput())
        using (var outAll = new FakeOutput())
        {
            capA.Start();
            capB.Start();
            capSelf.Start();
            cap4th.Start();
            WaitForRunning(capA);
            WaitForRunning(capB);
            WaitForRunning(capSelf);
            WaitForRunning(cap4th);

            SourceId sA = engine.AddSource(capA.Queue);
            SourceId sB = engine.AddSource(capB.Queue);
            SourceId sSelf = engine.AddSource(capSelf.Queue);
            engine.AddSource(cap4th.Queue);

            OutputId oA = engine.AddOutput(outA.Queue);
            OutputId oB = engine.AddOutput(outB.Queue);
            OutputId oAll = engine.AddOutput(outAll.Queue);

            var on = new Route(true, 1f, false);
            // A-out: B + Self
            engine.SetRoute(sB, oA, on);
            engine.SetRoute(sSelf, oA, on);
            // B-out: A + Self
            engine.SetRoute(sA, oB, on);
            engine.SetRoute(sSelf, oB, on);
            // All-out: A + B + Self
            engine.SetRoute(sA, oAll, on);
            engine.SetRoute(sB, oAll, on);
            engine.SetRoute(sSelf, oAll, on);

            outA.Start();
            outB.Start();
            outAll.Start();
            engine.Start();

            // #15: settle 1s, then record 1s
            Thread.Sleep(1_000);
            StartRecording(SampleRate, outA, outB, outAll);
            WaitRecordingDone(outA, outB, outAll);

            double marginA = ComputeMargin(outA.TakeRecording(), present: [700, 1_100], absent: [500, 1_700], out string detailA);
            double marginB = ComputeMargin(outB.TakeRecording(), present: [500, 1_100], absent: [700, 1_700], out string detailB);
            double marginAll = ComputeMargin(outAll.TakeRecording(), present: [500, 700, 1_100], absent: [1_700], out string detailAll);
            bool pass15 = marginA >= 40.0 && marginB >= 40.0 && marginAll >= 40.0;
            Record(15, pass15, $"A-out(margin={marginA:F1} dB: {detailA}) | B-out(margin={marginB:F1} dB: {detailB}) | All(margin={marginAll:F1} dB: {detailAll})");

            // #16: exit worker A (500 Hz) while running -> only capA becomes Lost; after 1s, other selected tones > 500 Hz by >= 40 dB
            wA.ExitAndWait();
            bool aLost = SpinWait.SpinUntil(() => capA.Status.State == CaptureState.Lost, 2_000);
            Thread.Sleep(1_000);

            bool othersRunning =
                capB.Status.State == CaptureState.Running &&
                capSelf.Status.State == CaptureState.Running &&
                cap4th.Status.State == CaptureState.Running;

            StartRecording(SampleRate, outB, outAll);
            WaitRecordingDone(outB, outAll);

            float[] recB16 = outB.TakeRecording();
            float[] recAll16 = outAll.TakeRecording();
            double b1100 = MeasureDbfs(recB16, 1_100);
            double b500 = MeasureDbfs(recB16, 500);
            double all700 = MeasureDbfs(recAll16, 700);
            double all1100 = MeasureDbfs(recAll16, 1_100);
            double all500 = MeasureDbfs(recAll16, 500);
            double diffB16 = b1100 - b500;
            double diffAll16 = Math.Min(all700, all1100) - all500;
            bool pass16 = aLost && othersRunning && diffB16 >= 40.0 && diffAll16 >= 40.0;
            Record(16, pass16,
                $"LostA={aLost}, OthersRunning={othersRunning}, " +
                $"B-out(1100={b1100:F1}, 500={b500:F1}, diff={diffB16:F1} dB), " +
                $"All(700={all700:F1}, 1100={all1100:F1}, 500={all500:F1}, diff={diffAll16:F1} dB)");

            engine.Stop();
            outA.Stop();
            outB.Stop();
            outAll.Stop();
            capA.Stop();
            capB.Stop();
            capSelf.Stop();
            cap4th.Stop();
        }

        // #17 and #18 with fresh 4 workers
        using (var wA = SpawnWorker(500))
        using (var wB = SpawnWorker(700))
        using (var wSelf = SpawnWorker(1_100))
        using (var w4th = SpawnWorker(1_700))
        using (var capA = AudioCapture.ForApp(wA.Key))
        using (var capB = AudioCapture.ForApp(wB.Key))
        using (var capSelf = AudioCapture.ForApp(wSelf.Key))
        using (var cap4th = AudioCapture.ForApp(w4th.Key))
        using (var engine = new MixEngine())
        using (var outA = new FakeOutput())
        using (var outB = new FakeOutput())
        using (var outAll = new FakeOutput())
        {
            capA.Start();
            capB.Start();
            capSelf.Start();
            cap4th.Start();
            WaitForRunning(capA);
            WaitForRunning(capB);
            WaitForRunning(capSelf);
            WaitForRunning(cap4th);

            SourceId sA = engine.AddSource(capA.Queue);
            SourceId sB = engine.AddSource(capB.Queue);
            SourceId sSelf = engine.AddSource(capSelf.Queue);
            engine.AddSource(cap4th.Queue);
            OutputId oA = engine.AddOutput(outA.Queue);
            OutputId oB = engine.AddOutput(outB.Queue);
            OutputId oAll = engine.AddOutput(outAll.Queue);

            var on = new Route(true, 1f, false);
            var off = new Route(false, 1f, false);
            engine.SetRoute(sA, oA, on);
            engine.SetRoute(sB, oB, on);
            engine.SetRoute(sSelf, oAll, on);

            outA.Start();
            outB.Start();
            outAll.Start();
            engine.Start();
            Thread.Sleep(500);

            // #17: Stop -> clear all routes -> Start -> all outputs must be exact 0 -> enable 1 route (sB -> oA) -> only 700 Hz arrives on oA
            engine.Stop();
            engine.SetRoute(sA, oA, off);
            engine.SetRoute(sB, oB, off);
            engine.SetRoute(sSelf, oAll, off);
            outA.Queue.Flush();
            outB.Queue.Flush();
            outAll.Queue.Flush();

            engine.Start();
            Thread.Sleep(200);
            StartRecording(SampleRate / 2, outA, outB, outAll); // 0.5 s while unrouted
            WaitRecordingDone(outA, outB, outAll);

            bool allSilentBefore =
                IsAllZero(outA.TakeRecording()) &&
                IsAllZero(outB.TakeRecording()) &&
                IsAllZero(outAll.TakeRecording());

            engine.SetRoute(sB, oA, on);
            Thread.Sleep(500);
            StartRecording(SampleRate, outA, outB, outAll);
            WaitRecordingDone(outA, outB, outAll);

            double margin17 = ComputeMargin(outA.TakeRecording(), present: [700], absent: [500, 1_100, 1_700], out string detail17);
            bool othersStillSilent = IsAllZero(outB.TakeRecording()) && IsAllZero(outAll.TakeRecording());
            bool pass17 = allSilentBefore && othersStillSilent && margin17 >= 40.0;
            Record(17, pass17, $"AllSilentBefore={allSilentBefore}, OthersSilentAfter={othersStillSilent}, A-out(margin={margin17:F1} dB: {detail17})");

            // #18: Run 7s without load -> Stop -> apply CPU load (logical processor count threads) -> Start -> run 7s -> Stop
            engine.Stop();
            engine.SetRoute(sB, oA, on);
            engine.SetRoute(sSelf, oA, on);
            engine.SetRoute(sA, oB, on);
            engine.SetRoute(sSelf, oB, on);
            engine.SetRoute(sA, oAll, on);
            engine.SetRoute(sB, oAll, on);
            engine.SetRoute(sSelf, oAll, on);

            engine.Start();
            outA.Queue.Flush();
            outB.Queue.Flush();
            outAll.Queue.Flush();
            Thread.Sleep(7_000);
            EngineStatus idleStatus = engine.Status;
            long[] idleSilence = [outA.Queue.Stats.SilenceFrames, outB.Queue.Stats.SilenceFrames, outAll.Queue.Stats.SilenceFrames];
            engine.Stop();

            using var loadCts = new CancellationTokenSource();
            int loadCount = Environment.ProcessorCount;
            var loadThreads = new Thread[loadCount];
            for (int i = 0; i < loadCount; i++)
            {
                loadThreads[i] = new Thread(() =>
                {
                    double x = 1.0;
                    while (!loadCts.IsCancellationRequested)
                        x = Math.Sin(x + 1.0);
                    GC.KeepAlive(x);
                })
                { IsBackground = true };
                loadThreads[i].Start();
            }

            EngineStatus loadStatus;
            long[] loadSilence;
            try
            {
                Thread.Sleep(200);
                engine.Start();
                outA.Queue.Flush();
                outB.Queue.Flush();
                outAll.Queue.Flush();
                Thread.Sleep(7_000);
                loadStatus = engine.Status;
                loadSilence = [outA.Queue.Stats.SilenceFrames, outB.Queue.Stats.SilenceFrames, outAll.Queue.Stats.SilenceFrames];
                engine.Stop();
            }
            finally
            {
                loadCts.Cancel();
                foreach (Thread t in loadThreads)
                    t.Join(2_000);
            }

            bool pass18 = idleStatus.SkippedBlocks == 0 && loadStatus.SkippedBlocks == 0 &&
                          idleStatus.State == EngineState.Running && loadStatus.State == EngineState.Running;
            Record(18, pass18,
                $"NoLoad(Blocks={idleStatus.Blocks}, Skipped={idleStatus.SkippedBlocks}, MaxDelay={idleStatus.MaxDelayMs:F2} ms, Silence=[{string.Join(", ", idleSilence)}]) | " +
                $"Load({loadCount}T: Blocks={loadStatus.Blocks}, Skipped={loadStatus.SkippedBlocks}, MaxDelay={loadStatus.MaxDelayMs:F2} ms, Silence=[{string.Join(", ", loadSilence)}])");

            outA.Stop();
            outB.Stop();
            outAll.Stop();
            capA.Stop();
            capB.Stop();
            capSelf.Stop();
            cap4th.Stop();
        }

        Console.WriteLine($"Total elapsed: {totalSw.Elapsed.TotalSeconds:F1} s | Overall: {(allPassed ? "PASS" : "FAIL")}");
        return allPassed ? 0 : 1;
    }

    private static void WaitForRunning(AudioCapture capture)
    {
        if (!SpinWait.SpinUntil(() => capture.Status.State == CaptureState.Running ||
                                      capture.Status.State is CaptureState.Lost or CaptureState.Failed, 5_000))
            throw new TimeoutException($"Timed out waiting for capture Running: {capture.Status}");
        if (capture.Status.State != CaptureState.Running)
            throw new InvalidOperationException($"Capture failed to start: {capture.Status}");
    }

    private static void StartRecording(int frames, params FakeOutput[] outputs)
    {
        foreach (FakeOutput o in outputs)
            o.BeginRecord(frames);
    }

    private static void WaitRecordingDone(params FakeOutput[] outputs)
    {
        foreach (FakeOutput o in outputs)
            o.WaitRecordComplete(5_000);
    }

    private static bool IsAllZero(ReadOnlySpan<float> samples)
    {
        for (int i = 0; i < samples.Length; i++)
        {
            if (samples[i] != 0f)
                return false;
        }

        return true;
    }

    private static double ComputeMargin(ReadOnlySpan<float> samples, double[] present, double[] absent, out string detail)
    {
        double minPresent = double.PositiveInfinity;
        double maxAbsent = double.NegativeInfinity;
        var parts = new List<string>();
        foreach (double f in Frequencies)
        {
            double db = MeasureDbfs(samples, f);
            parts.Add($"{f:F0}={db:F1}");
            if (Array.IndexOf(present, f) >= 0 && db < minPresent)
                minPresent = db;
            if (Array.IndexOf(absent, f) >= 0 && db > maxAbsent)
                maxAbsent = db;
        }

        detail = string.Join(", ", parts);
        return minPresent - maxAbsent;
    }

    private static double MeasureDbfs(ReadOnlySpan<float> samples, double freqHz)
    {
        double re = 0;
        double im = 0;
        double omega = 2.0 * Math.PI * freqHz / SampleRate;
        for (int i = 0; i < samples.Length; i++)
        {
            double angle = omega * i;
            re += samples[i] * Math.Cos(angle);
            im -= samples[i] * Math.Sin(angle);
        }

        double amp = 2.0 * Math.Sqrt(re * re + im * im) / samples.Length;
        return 20.0 * Math.Log10(Math.Max(amp, 1e-10));
    }

    private static WorkerProcess SpawnWorker(double freqHz)
    {
        string processPath = Environment.ProcessPath
            ?? throw new InvalidOperationException("Environment.ProcessPath is null.");
        string[] cmdArgs = Environment.GetCommandLineArgs();
        string arguments = Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? $"\"{cmdArgs[0]}\" --worker {freqHz.ToString(CultureInfo.InvariantCulture)}"
            : $"--worker {freqHz.ToString(CultureInfo.InvariantCulture)}";

        var psi = new ProcessStartInfo
        {
            FileName = processPath,
            Arguments = arguments,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start worker.");
        string? line = proc.StandardOutput.ReadLine();
        if (line != "READY")
        {
            KillAndDispose(proc);
            throw new InvalidOperationException($"Worker did not report READY (got '{line}').");
        }

        if (!CheckWin32.TryGetProcessStartTime(proc.Id, out long startTime))
        {
            KillAndDispose(proc);
            throw new InvalidOperationException("Failed to get worker start time.");
        }

        return new WorkerProcess(proc, new ProcessKey(proc.Id, startTime));
    }

    private static void KillAndDispose(Process proc)
    {
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(3_000);
            }
        }
        catch
        {
        }
        finally
        {
            proc.Dispose();
        }
    }

    private sealed class WorkerProcess(Process process, ProcessKey key) : IDisposable
    {
        public ProcessKey Key { get; } = key;

        public void ExitAndWait()
        {
            try
            {
                if (!process.HasExited)
                {
                    process.StandardInput.WriteLine("EXIT");
                    process.StandardInput.Flush();
                    if (!process.WaitForExit(3_000))
                        process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }
        }

        public void Dispose()
        {
            ExitAndWait();
            KillAndDispose(process);
        }
    }

    private sealed class FakeOutput : IDisposable
    {
        private readonly Lock recLock = new();
        private readonly ManualResetEventSlim recordDone = new(true);
        private float[]? recordBuffer;
        private int recordPos;
        private volatile bool stopping;
        private Thread? thread;

        public AudioQueue Queue { get; } = new();

        public void Start()
        {
            stopping = false;
            thread = new Thread(Run) { IsBackground = true, Name = "FakeOutput" };
            thread.Start();
        }

        public void BeginRecord(int frames)
        {
            lock (recLock)
            {
                recordBuffer = new float[frames];
                recordPos = 0;
                recordDone.Reset();
            }
        }

        public void WaitRecordComplete(int timeoutMs)
        {
            if (!recordDone.Wait(timeoutMs))
                throw new TimeoutException("Timed out waiting for FakeOutput recording.");
        }

        public float[] TakeRecording()
        {
            lock (recLock)
                return recordBuffer ?? [];
        }

        public void Stop()
        {
            stopping = true;
            thread?.Join(3_000);
            thread = null;
        }

        private void Run()
        {
            uint taskIndex = 0;
            nint mmcss = AvSetMmThreadCharacteristicsW("Audio", ref taskIndex);
            nint timer = CreateWaitableTimerExW(0, null, 0x00000002, 0x00100000 | 0x0002);
            var block = new float[BlockFrames];
            long freq = Stopwatch.Frequency;
            long start = Stopwatch.GetTimestamp();
            long n = 0;

            try
            {
                Queue.Flush();
                while (!stopping)
                {
                    long target = start + (long)(((Int128)n * freq) / 100);
                    long now = Stopwatch.GetTimestamp();
                    if (now < target)
                    {
                        if (timer != 0)
                        {
                            long hns = (long)(((Int128)(target - now) * 10_000_000) / freq);
                            if (hns <= 0)
                                hns = 1;
                            long due = -hns;
                            if (SetWaitableTimerEx(timer, ref due, 0, 0, 0, 0, 0))
                                WaitForSingleObject(timer, 1_000);
                        }
                        else
                        {
                            Thread.Sleep(1);
                        }

                        continue;
                    }

                    Queue.Read(block);
                    lock (recLock)
                    {
                        if (recordBuffer is not null && recordPos < recordBuffer.Length)
                        {
                            int copy = Math.Min(BlockFrames, recordBuffer.Length - recordPos);
                            Array.Copy(block, 0, recordBuffer, recordPos, copy);
                            recordPos += copy;
                            if (recordPos >= recordBuffer.Length)
                                recordDone.Set();
                        }
                    }

                    n++;
                }
            }
            finally
            {
                if (timer != 0)
                    CloseHandle(timer);
                if (mmcss != 0)
                    AvRevertMmThreadCharacteristics(mmcss);
            }
        }

        public void Dispose()
        {
            Stop();
            recordDone.Dispose();
        }
    }
}
