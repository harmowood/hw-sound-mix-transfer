using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using HwSoundMix.Capture;
using HwSoundMix.Mixing;

namespace HwSoundMix.Capture.Check;

internal static class Program
{
    private const int SampleRate = MixFormat.SampleRate;
    private const int BlockFrames = MixFormat.BlockFrames;

    public static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("HwSoundMix.Capture.Check requires Windows.");
            return 2;
        }

        if (args.Length >= 2 && args[0] == "--worker")
            return RunWorker(double.Parse(args[1], CultureInfo.InvariantCulture));

        return RunChecks();
    }

    private static int RunWorker(double initialFreqHz)
    {
        var children = new List<Process>();
        using var player = new TonePlayer(initialFreqHz);
        try
        {
            player.Start();
            Console.WriteLine("READY");
            Console.Out.Flush();

            string? line;
            while ((line = Console.ReadLine()) is not null)
            {
                if (line.Equals("EXIT", StringComparison.OrdinalIgnoreCase))
                    break;

                if (line.StartsWith("FREQ ", StringComparison.OrdinalIgnoreCase))
                {
                    double hz = double.Parse(line[5..], CultureInfo.InvariantCulture);
                    player.SetFrequency(hz);
                    Console.WriteLine("OK");
                    Console.Out.Flush();
                }
                else if (line.StartsWith("SPAWN ", StringComparison.OrdinalIgnoreCase))
                {
                    double hz = double.Parse(line[6..], CultureInfo.InvariantCulture);
                    Process child = StartSelfWorker(hz);
                    children.Add(child);
                    string? readyLine = child.StandardOutput.ReadLine();
                    Console.WriteLine(readyLine == "READY" ? $"SPAWNED {child.Id}" : "FAILED");
                    Console.Out.Flush();
                }
            }

            return 0;
        }
        finally
        {
            foreach (Process child in children)
                KillAndDispose(child);
        }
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

        // #13: Simultaneous 500 Hz and 700 Hz in two separate child processes
        using (var childA = SpawnWorker(500))
        using (var childB = SpawnWorker(700))
        using (var capA = AudioCapture.ForApp(childA.Key))
        using (var capB = AudioCapture.ForApp(childB.Key))
        {
            capA.Start();
            capB.Start();
            WaitForState(capA, CaptureState.Running, 5_000);
            WaitForState(capB, CaptureState.Running, 5_000);

            (float[] samplesA, float[] samplesB) = RecordWindowDual(capA, capB, skipSeconds: 1, measureSeconds: 1);
            capA.Stop();
            capB.Stop();

            double a500 = MeasureFrequencyDbfs(samplesA, 500);
            double a700 = MeasureFrequencyDbfs(samplesA, 700);
            double b500 = MeasureFrequencyDbfs(samplesB, 500);
            double b700 = MeasureFrequencyDbfs(samplesB, 700);
            double diffA = a500 - a700;
            double diffB = b700 - b500;
            bool pass = diffA >= 40.0 && diffB >= 40.0;
            Record(13, pass,
                $"A: 500Hz={a500:F1} dBFS, 700Hz={a700:F1} dBFS (diff={diffA:F1} dB) | " +
                $"B: 700Hz={b700:F1} dBFS, 500Hz={b500:F1} dBFS (diff={diffB:F1} dB)");
        }

        // #14: Child spawns grandchild playing 900 Hz AFTER capture started
        using (var childA = SpawnWorker(500))
        using (var capA = AudioCapture.ForApp(childA.Key))
        {
            capA.Start();
            WaitForState(capA, CaptureState.Running, 5_000);

            string spawnResp = childA.SendCommand("SPAWN 900");
            bool spawned = spawnResp.StartsWith("SPAWNED ", StringComparison.Ordinal);
            float[] samples = RecordWindow(capA, skipSeconds: 1, measureSeconds: 1);
            capA.Stop();

            double db900 = MeasureFrequencyDbfs(samples, 900);
            double db1100 = MeasureFrequencyDbfs(samples, 1_100);
            double diff = db900 - db1100;
            bool pass = spawned && diff >= 40.0;
            Record(14, pass, $"900Hz={db900:F1} dBFS, 1100Hz={db1100:F1} dBFS (diff={diff:F1} dB)");
        }

        // #15: Target exits while another process of the same executable keeps playing
        using (var childA = SpawnWorker(500))
        using (var childB = SpawnWorker(700))
        using (var capA = AudioCapture.ForApp(childA.Key))
        {
            capA.Start();
            WaitForState(capA, CaptureState.Running, 5_000);
            DrainBriefly(capA, 200);

            var sw = Stopwatch.StartNew();
            childA.ExitAndWait();
            bool lostInTime = SpinWait.SpinUntil(() => capA.Status.State == CaptureState.Lost, 1_000);
            long elapsedMs = sw.ElapsedMilliseconds;

            var block = new float[BlockFrames];
            Array.Fill(block, 1f);
            capA.Queue.Read(block);
            bool silent = block.All(x => x == 0f);
            CaptureStatus st = capA.Status;
            bool pass = lostInTime && st.State == CaptureState.Lost && st.ErrorCode == 0 && silent;
            Record(15, pass, $"State={st.State}, ErrorCode=0x{st.ErrorCode:X8}, LostIn={elapsedMs} ms, QueueSilent={silent}");
        }

        // #16: Capture 500 Hz -> Stop -> switch target to 700 Hz -> wait 1s -> Start
        using (var childA = SpawnWorker(500))
        using (var capA = AudioCapture.ForApp(childA.Key))
        {
            capA.Start();
            WaitForState(capA, CaptureState.Running, 5_000);
            DrainBriefly(capA, 500);
            capA.Stop();

            childA.SendCommand("FREQ 700");
            Thread.Sleep(1_000);

            capA.Start();
            WaitForState(capA, CaptureState.Running, 5_000);
            float[] samples = RecordWindow(capA, skipSeconds: 1, measureSeconds: 1);
            capA.Stop();

            double db500 = MeasureFrequencyDbfs(samples, 500);
            double db700 = MeasureFrequencyDbfs(samples, 700);
            double diff = db700 - db500;
            bool pass = diff >= 40.0;
            Record(16, pass, $"500Hz={db500:F1} dBFS, 700Hz={db700:F1} dBFS (700-500={diff:F1} dB)");
        }

        // #17: Wrong StartTime (Lost), nonexistent process (Lost), self (Failed), parent (Failed)
        using (var childA = SpawnWorker(500))
        {
            CaptureStatus wrongTime = StartAndWaitTerminal(AudioCapture.ForApp(new ProcessKey(childA.Key.ProcessId, childA.Key.StartTime + 1)));

            int missingPid = FindUnusedPid();
            CaptureStatus missing = StartAndWaitTerminal(AudioCapture.ForApp(new ProcessKey(missingPid, 1)));

            CheckWin32.TryGetProcessStartTime(Environment.ProcessId, out long selfStart);
            CaptureStatus selfStatus = StartAndWaitTerminal(AudioCapture.ForApp(new ProcessKey(Environment.ProcessId, selfStart)));

            List<int> ancestors = CheckWin32.GetAncestorPids(Environment.ProcessId);
            CaptureStatus parentStatus = default;
            bool parentTested = false;
            foreach (int ancPid in ancestors)
            {
                if (CheckWin32.TryGetProcessStartTime(ancPid, out long ancStart))
                {
                    parentStatus = StartAndWaitTerminal(AudioCapture.ForApp(new ProcessKey(ancPid, ancStart)));
                    parentTested = true;
                    break;
                }
            }

            bool pass =
                wrongTime.State == CaptureState.Lost &&
                missing.State == CaptureState.Lost &&
                selfStatus.State == CaptureState.Failed &&
                parentTested && parentStatus.State == CaptureState.Failed;
            Record(17, pass,
                $"WrongTime={wrongTime.State}(0x{wrongTime.ErrorCode:X8}), " +
                $"Missing={missing.State}(0x{missing.ErrorCode:X8}), " +
                $"Self={selfStatus.State}(0x{selfStatus.ErrorCode:X8}), " +
                $"Parent={parentStatus.State}(0x{parentStatus.ErrorCode:X8}, tested={parentTested})");
        }

        // #18: Call GetApps from an STA thread while target is playing
        using (var childA = SpawnWorker(500))
        {
            Thread.Sleep(300);
            IReadOnlyList<PlayingApp> apps = RunOnStaThread(CaptureSources.GetApps);
            int targetMatches = apps.Count(a => a.Key == childA.Key);
            var forbiddenPids = new HashSet<int>(CheckWin32.GetAncestorPids(Environment.ProcessId))
            {
                Environment.ProcessId
            };
            bool hasSelfOrAncestor = apps.Any(a => forbiddenPids.Contains(a.Key.ProcessId));
            bool pass = targetMatches == 1 && !hasSelfOrAncestor;
            Record(18, pass, $"AppCount={apps.Count}, TargetMatches={targetMatches}, ContainsSelfOrAncestor={hasSelfOrAncestor}");
        }

        // #19: Capture for 10 seconds -> CapturedFrames within 480,000 +- 2%, Discontinuities == 0
        using (var childA = SpawnWorker(500))
        using (var capA = AudioCapture.ForApp(childA.Key))
        {
            capA.Start();
            WaitForState(capA, CaptureState.Running, 5_000);
            var block = new float[BlockFrames];
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < TimeSpan.FromSeconds(10))
            {
                while (capA.Queue.Stats.QueuedFrames >= BlockFrames)
                    capA.Queue.Read(block);
                Thread.Sleep(5);
            }

            CaptureStatus st = capA.Status;
            capA.Stop();

            bool framesOk = st.CapturedFrames >= 470_400 && st.CapturedFrames <= 489_600;
            bool pass = framesOk && st.Discontinuities == 0 && st.State == CaptureState.Running;
            Record(19, pass, $"State={st.State}, CapturedFrames={st.CapturedFrames}, Discontinuities={st.Discontinuities}");
        }

        // #20: STA GetMicrophones (count only), nonexistent ID (Lost), render device ID (Failed)
        {
            IReadOnlyList<Microphone> mics = RunOnStaThread(CaptureSources.GetMicrophones);
            CaptureStatus missingMic = StartAndWaitTerminal(
                AudioCapture.ForMicrophone("{0.0.1.00000000}.{00000000-0000-0000-0000-000000000000}"));

            string? renderId = CheckWin32.GetDefaultRenderDeviceId();
            CaptureStatus renderMic = renderId is not null
                ? StartAndWaitTerminal(AudioCapture.ForMicrophone(renderId))
                : default;

            bool pass =
                missingMic.State == CaptureState.Lost &&
                renderId is not null &&
                renderMic.State == CaptureState.Failed;
            Record(20, pass,
                $"MicCount={mics.Count}, MissingMic={missingMic.State}(0x{missingMic.ErrorCode:X8}), " +
                $"RenderAsMic={renderMic.State}(0x{renderMic.ErrorCode:X8})");
        }

        Console.WriteLine($"Total elapsed: {totalSw.Elapsed.TotalSeconds:F1} s | Overall: {(allPassed ? "PASS" : "FAIL")}");
        return allPassed ? 0 : 1;
    }

    private static T RunOnStaThread<T>(Func<T> action)
    {
        T? result = default;
        ExceptionDispatchInfo? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = action();
            }
            catch (Exception ex)
            {
                error = ExceptionDispatchInfo.Capture(ex);
            }
        })
        { IsBackground = true };
        if (OperatingSystem.IsWindows())
            thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        error?.Throw();
        return result!;
    }

    private static CaptureStatus StartAndWaitTerminal(AudioCapture capture)
    {
        using (capture)
        {
            capture.Start();
            SpinWait.SpinUntil(() => capture.Status.State is CaptureState.Lost or CaptureState.Failed, 5_000);
            CaptureStatus st = capture.Status;
            capture.Stop();
            return st;
        }
    }

    private static void WaitForState(AudioCapture capture, CaptureState expected, int timeoutMs)
    {
        if (!SpinWait.SpinUntil(() => capture.Status.State == expected ||
                                      capture.Status.State is CaptureState.Lost or CaptureState.Failed, timeoutMs))
        {
            throw new TimeoutException($"Timed out waiting for {expected}, current={capture.Status}.");
        }

        if (capture.Status.State != expected)
            throw new InvalidOperationException($"Expected {expected}, got {capture.Status}.");
    }

    private static void DrainBriefly(AudioCapture capture, int ms)
    {
        var block = new float[BlockFrames];
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            while (capture.Queue.Stats.QueuedFrames >= BlockFrames)
                capture.Queue.Read(block);
            Thread.Sleep(5);
        }
    }

    private static float[] RecordWindow(AudioCapture capture, int skipSeconds, int measureSeconds)
    {
        int skipFrames = skipSeconds * SampleRate;
        int measureFrames = measureSeconds * SampleRate;
        var result = new float[measureFrames];
        var block = new float[BlockFrames];
        int skipped = 0;
        int written = 0;

        var sw = Stopwatch.StartNew();
        long nextTickMs = 10;
        while (written < measureFrames && sw.Elapsed < TimeSpan.FromSeconds(skipSeconds + measureSeconds + 3))
        {
            while (sw.ElapsedMilliseconds < nextTickMs)
                Thread.Sleep(1);
            nextTickMs += 10;

            capture.Queue.Read(block);
            if (skipped < skipFrames)
            {
                skipped += BlockFrames;
            }
            else
            {
                int copy = Math.Min(BlockFrames, measureFrames - written);
                Array.Copy(block, 0, result, written, copy);
                written += copy;
            }
        }

        return result;
    }

    private static (float[] A, float[] B) RecordWindowDual(AudioCapture capA, AudioCapture capB, int skipSeconds, int measureSeconds)
    {
        int skipFrames = skipSeconds * SampleRate;
        int measureFrames = measureSeconds * SampleRate;
        var resultA = new float[measureFrames];
        var resultB = new float[measureFrames];
        var blockA = new float[BlockFrames];
        var blockB = new float[BlockFrames];
        int skipped = 0;
        int written = 0;

        var sw = Stopwatch.StartNew();
        long nextTickMs = 10;
        while (written < measureFrames && sw.Elapsed < TimeSpan.FromSeconds(skipSeconds + measureSeconds + 3))
        {
            while (sw.ElapsedMilliseconds < nextTickMs)
                Thread.Sleep(1);
            nextTickMs += 10;

            capA.Queue.Read(blockA);
            capB.Queue.Read(blockB);
            if (skipped < skipFrames)
            {
                skipped += BlockFrames;
            }
            else
            {
                int copy = Math.Min(BlockFrames, measureFrames - written);
                Array.Copy(blockA, 0, resultA, written, copy);
                Array.Copy(blockB, 0, resultB, written, copy);
                written += copy;
            }
        }

        return (resultA, resultB);
    }

    private static double MeasureFrequencyDbfs(ReadOnlySpan<float> samples, double freqHz)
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

    private static int FindUnusedPid()
    {
        for (int pid = 999_996; pid >= 400_000; pid -= 4)
        {
            nint handle = CheckWin32.OpenProcess(CheckWin32.ProcessQueryLimitedInformation, 0, (uint)pid);
            if (handle == 0)
            {
                if (System.Runtime.InteropServices.Marshal.GetLastPInvokeError() == 87)
                    return pid;
            }
            else
            {
                CheckWin32.CloseHandle(handle);
            }
        }

        return 999_996;
    }

    private static WorkerProcess SpawnWorker(double freqHz)
    {
        Process process = StartSelfWorker(freqHz);
        string? line = process.StandardOutput.ReadLine();
        if (line != "READY")
        {
            KillAndDispose(process);
            throw new InvalidOperationException($"Worker failed to start (stdout='{line}').");
        }

        if (!CheckWin32.TryGetProcessStartTime(process.Id, out long startTime))
        {
            KillAndDispose(process);
            throw new InvalidOperationException("Failed to read worker start time.");
        }

        return new WorkerProcess(process, new ProcessKey(process.Id, startTime));
    }

    private static Process StartSelfWorker(double freqHz)
    {
        string processPath = Environment.ProcessPath
            ?? throw new InvalidOperationException("Environment.ProcessPath is null.");
        string[] cmdArgs = Environment.GetCommandLineArgs();
        string fileName = processPath;
        string arguments;

        if (Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            arguments = $"\"{cmdArgs[0]}\" --worker {freqHz.ToString(CultureInfo.InvariantCulture)}";
        }
        else
        {
            arguments = $"--worker {freqHz.ToString(CultureInfo.InvariantCulture)}";
        }

        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        return Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch worker process.");
    }

    private static void KillAndDispose(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(3_000);
            }
        }
        catch
        {
        }
        finally
        {
            process.Dispose();
        }
    }

    private sealed class WorkerProcess : IDisposable
    {
        private readonly Process process;

        public ProcessKey Key { get; }

        public WorkerProcess(Process process, ProcessKey key)
        {
            this.process = process;
            Key = key;
        }

        public string SendCommand(string command)
        {
            process.StandardInput.WriteLine(command);
            process.StandardInput.Flush();
            return process.StandardOutput.ReadLine() ?? string.Empty;
        }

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
}
