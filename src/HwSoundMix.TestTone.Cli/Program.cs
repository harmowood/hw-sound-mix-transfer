using System.Globalization;
using System.Text.Json;

namespace HwSoundMix.TestTone.Cli;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static int Main(string[] args) => Run(args, Console.Out, Console.Error);

    internal static int Run(string[] args, TextWriter output, TextWriter error) =>
        Run(args, output, error, RecordingFixtureGenerator.Write);

    internal static int Run(string[] args, TextWriter output, TextWriter error, Action<Stream, RecordingFixtureOptions> fixtureWriter)
    {
        if (args is ["check-recording", ..])
            return CheckRecording(args, output, error);
        if (args is ["generate-recording", ..])
            return GenerateRecording(args, error, fixtureWriter);
        if (args is ["generate", ..] && ParseGenerateOptions(args.AsSpan(1), out string destination, out bool overwrite))
            return Generate(destination, overwrite, error);
        if (args is ["analyze", ..] && ParseAnalyzeOptions(args.AsSpan(1), out string input, out double minTail, out bool json, out int repeat))
            return Analyze(input, minTail, repeat, json, output, error);

        error.WriteLine("hwtone generate --out <file> [--force]");
        error.WriteLine("hwtone generate-recording --out <file> --freq <Hz> [--duration <seconds>] [--sync-freq <Hz>] [--sync-ms <ms>] [--force]");
        error.WriteLine("hwtone analyze <file> [--min-tail <seconds>] [--repeat <1-30>] [--json] (WAV <= 120 s)");
        error.WriteLine("hwtone check-recording <session-dir> [--sync-freq <Hz>] [--sync-ms <ms>] " +
            "[--max-drift-samples <N>] [--exclude-track <filename> --exclude-freq <Hz>] [--max-leak-db <dB>] [--json]");
        return 2;
    }

    private static int GenerateRecording(string[] args, TextWriter error, Action<Stream, RecordingFixtureOptions> writer)
    {
        string? destination = null;
        double? frequencyHz = null;
        int durationSeconds = 900;
        double syncFrequencyHz = 1000;
        int syncMs = 100;
        bool overwrite = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);

        try
        {
            for (int i = 1; i < args.Length; i++)
            {
                string key = args[i];
                if (!seen.Add(key)) throw new ArgumentException();
                if (key == "--force")
                {
                    overwrite = true;
                    continue;
                }
                if (++i == args.Length) throw new ArgumentException();
                string value = args[i];
                double Number() => double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
                switch (key)
                {
                    case "--out" when IsFile(value):
                        destination = value;
                        break;
                    case "--freq":
                        frequencyHz = Number();
                        break;
                    case "--duration":
                        durationSeconds = int.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture);
                        break;
                    case "--sync-freq":
                        syncFrequencyHz = Number();
                        break;
                    case "--sync-ms":
                        syncMs = int.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture);
                        break;
                    default:
                        throw new ArgumentException();
                }
            }
            if (destination is null || frequencyHz is null)
                throw new ArgumentException();

            var options = new RecordingFixtureOptions(frequencyHz.Value, durationSeconds, syncFrequencyHz, syncMs);
            RecordingFixtureGenerator.Validate(options);

            string fullDestination = Path.GetFullPath(destination);
            if (!overwrite && File.Exists(fullDestination))
                throw new IOException("Destination already exists.");

            string directory = Path.GetDirectoryName(fullDestination) ?? throw new ArgumentException();
            string tempPath = Path.Combine(directory, $".hwtone-{Guid.NewGuid():N}.tmp");
            bool created = false;
            try
            {
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    writer(stream, options);
                }
                File.Move(tempPath, fullDestination, overwrite);
                return 0;
            }
            catch
            {
                if (created)
                {
                    try { File.Delete(tempPath); }
                    catch (Exception deleteEx) when (IsFileError(deleteEx)) { }
                }
                throw;
            }
        }
        catch (Exception ex) when (IsFileError(ex) || ex is FormatException or OverflowException)
        {
            error.WriteLine("Could not generate recording fixture WAV. Check options; an existing file requires --force.");
            return 2;
        }
    }

    private static int CheckRecording(string[] args, TextWriter output, TextWriter error)
    {
        bool json = args.Contains("--json");
        try
        {
            if (args.Length < 2 || !IsFile(args[1])) throw new ArgumentException();
            var options = new RecordingCheckOptions();
            var seen = new HashSet<string>();
            for (int i = 2; i < args.Length; i++)
            {
                string key = args[i];
                if (!seen.Add(key)) throw new ArgumentException();
                if (key == "--json") continue;
                if (++i == args.Length) throw new ArgumentException();
                string value = args[i];
                double Number() => double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
                options = key switch
                {
                    "--sync-freq" => options with { SyncFreq = Number() },
                    "--sync-ms" => options with { SyncMs = int.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture) },
                    "--max-drift-samples" => options with { MaxDriftSamples = long.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture) },
                    "--exclude-freq" => options with { ExcludeFreq = Number() },
                    "--exclude-track" => options with { ExcludeTrack = value },
                    "--max-leak-db" => options with { MaxLeakDb = Number() },
                    _ => throw new ArgumentException()
                };
            }
            RecordingReport report = RecordingCheck.Analyze(args[1], options);
            if (json) output.WriteLine(JsonSerializer.Serialize(report, JsonOptions));
            else
            {
                output.WriteLine($"{report.Result} totalSamples={report.TotalSamples} skippedBlocks={report.SkippedBlocks} " +
                    $"referenceTrack={report.ReferenceTrack ?? "none"} maxDriftSamples={report.MaxDriftSamples} " +
                    $"maxDriftMs={report.MaxDriftMs} excludedSourceDbfs={report.ExcludedSourceDbfs} sumLeakDbfs={report.SumLeakDbfs}");
                foreach (var track in report.Tracks)
                    output.WriteLine($"{track.File} startSample={track.StartSample} endSample={track.EndSample} startDriftSamples={track.StartDriftSamples} startDriftMs={track.StartDriftMs} endDriftSamples={track.EndDriftSamples} endDriftMs={track.EndDriftMs} maxDriftSamples={track.MaxDriftSamples} maxDriftMs={track.MaxDriftMs} totalSamples={track.TotalSamples} leakDbfs={track.LeakDbfs}");
                foreach (string code in report.Codes) output.WriteLine(code);
            }
            return report.Result == "pass" ? 0 : 1;
        }
        catch (Exception ex) when (IsFileError(ex) || ex is InvalidDataException or JsonException or FormatException or OverflowException)
        {
            if (json) output.WriteLine("""{"schema":1,"result":"error","codes":["INVALID_INPUT"]}""");
            else error.WriteLine("Invalid check-recording options or incomplete/invalid recording session.");
            return 2;
        }
    }

    private static bool ParseGenerateOptions(ReadOnlySpan<string> args, out string path, out bool overwrite)
    {
        path = "";
        overwrite = false;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--force" when !overwrite:
                    overwrite = true;
                    break;
                case "--out" when path.Length == 0 && i + 1 < args.Length && IsFile(args[i + 1]):
                    path = args[++i];
                    break;
                default:
                    return false;
            }
        }
        return path.Length > 0;
    }

    private static bool ParseAnalyzeOptions(ReadOnlySpan<string> args, out string path, out double minTail, out bool json, out int repeat)
    {
        path = "";
        minTail = 0;
        json = false;
        repeat = 1;
        bool hasRepeat = false;
        bool hasTail = false;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--json" when !json:
                    json = true;
                    break;
                case "--repeat" when !hasRepeat && i + 1 < args.Length:
                    if (!int.TryParse(args[++i], NumberStyles.None, CultureInfo.InvariantCulture, out repeat) ||
                        repeat is < 1 or > ToneAnalyzer.MaxRepeat)
                        return false;
                    hasRepeat = true;
                    break;
                case "--min-tail" when !hasTail && i + 1 < args.Length:
                    if (!double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out minTail) ||
                        !double.IsFinite(minTail) || minTail < 0)
                        return false;
                    hasTail = true;
                    break;
                case var file when path.Length == 0 && IsFile(file):
                    path = file;
                    break;
                default:
                    return false;
            }
        }
        return path.Length > 0;
    }

    private static bool IsFile(string argument) =>
        argument.Length > 0 && !argument.StartsWith("--", StringComparison.Ordinal);

    private static int Generate(string path, bool overwrite, TextWriter error)
    {
        try
        {
            using var stream = new FileStream(path, overwrite ? FileMode.Create : FileMode.CreateNew, FileAccess.Write);
            WaveFile.Write(stream, TestToneGenerator.Generate());
            return 0;
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            error.WriteLine("Could not write WAV. An existing file requires --force.");
            return 2;
        }
    }

    private static int Analyze(string path, double minTail, int repeat, bool json, TextWriter output, TextWriter error)
    {
        WaveInput wave;
        try
        {
            using var stream = File.OpenRead(path);
            wave = WaveFile.Read(stream);
        }
        catch (WaveInputException ex)
        {
            return ReportError(ex.Code, json, output, error);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return ReportError("NOT_FOUND", json, output, error);
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            return ReportError("BAD_WAV", json, output, error);
        }

        ChannelAnalysis[] channels = wave.Channels
            .Select(channel => ToneAnalyzer.Analyze(channel, wave.SampleRate, minTail, repeat)).ToArray();
        bool passed = channels.All(channel => channel.Codes.Count == 0);
        string result = passed ? "pass" : "fail";
        if (json)
        {
            output.WriteLine(JsonSerializer.Serialize(new { schema = 1, result, wave.SampleRate, channels }, JsonOptions));
        }
        else
        {
            output.WriteLine(result);
            for (int i = 0; i < channels.Length; i++)
            {
                ChannelAnalysis channel = channels[i];
                output.WriteLine($"Channel {i + 1}: {(channel.Codes.Count == 0 ? "pass" : string.Join(", ", channel.Codes))}");
                output.WriteLine($"  level {Format(channel.LevelDbfs, "F1", "dBFS")}, quiet {Format(channel.QuietDb, "F1", "dB")}, " +
                    $"gap {Format(channel.GapMs, "F0", "ms")}, tail {Format(channel.TailSec, "F3", "s")}");
                if (channel.Loss is { } loss)
                    output.WriteLine($"  compressed frames {loss.CompressedFrames}, silenced frames {loss.SilencedFrames}, " +
                        $"observable total {loss.ObservedFrames}, silence replacement in quiet gaps unobservable");
                foreach (ToneSegment segment in channel.Segments)
                {
                    output.WriteLine($"  tone at {segment.StartMs} ms: {segment.LengthMs} ms, " +
                        $"{Format(segment.FrequencyHz, "F2", "Hz")}, residual {Format(segment.ResidualDb, "F1", "dB")}");
                }
            }
        }
        return passed ? 0 : 1;
    }

    private static string Format(double? value, string format, string unit) =>
        value is double number ? $"{number.ToString(format, CultureInfo.InvariantCulture)} {unit}" : "n/a";

    private static int ReportError(string code, bool json, TextWriter output, TextWriter error)
    {
        if (json)
        {
            output.WriteLine(JsonSerializer.Serialize(new
            {
                schema = 1, result = "error", sampleRate = (int?)null, channels = Array.Empty<ChannelAnalysis>(), error = code
            }, JsonOptions));
        }
        else
        {
            error.WriteLine(code);
        }
        return 2;
    }

    private static bool IsFileError(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;
}
