using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HwSoundMix.TestTone.Cli;

public static class CliRunner
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length == 0)
        {
            WriteUsage(stderr);
            return 2;
        }

        return args[0] switch
        {
            "generate" => RunGenerate(args[1..], stdout, stderr),
            "analyze" => RunAnalyze(args[1..], stdout, stderr),
            _ => InvalidArgs(stderr, "Unknown command.")
        };
    }

    private static int RunGenerate(string[] args, TextWriter stdout, TextWriter stderr)
    {
        string? outPath = null;
        bool force = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--out")
            {
                if (outPath is not null || i + 1 >= args.Length)
                {
                    return InvalidArgs(stderr, "Missing or duplicate --out option.");
                }

                outPath = args[++i];
            }
            else if (arg == "--force")
            {
                if (force)
                {
                    return InvalidArgs(stderr, "Duplicate --force option.");
                }

                force = true;
            }
            else
            {
                return InvalidArgs(stderr, "Unexpected argument for generate.");
            }
        }

        if (string.IsNullOrWhiteSpace(outPath))
        {
            return InvalidArgs(stderr, "--out <file> is required.");
        }

        string displayName = SafeFileName(outPath);

        try
        {
            if (!force && File.Exists(outPath))
            {
                stderr.WriteLine($"ERROR: Output file already exists: {displayName} (use --force to overwrite)");
                return 2;
            }

            short[] samples = TestToneGenerator.GeneratePcm16();
            FileMode mode = force ? FileMode.Create : FileMode.CreateNew;
            using var stream = new FileStream(outPath, mode, FileAccess.Write, FileShare.None);
            WavFile.WritePcm16Mono(stream, samples, TestToneConstants.DefaultSampleRate);
            stdout.WriteLine($"Generated {displayName}");
            return 0;
        }
        catch (IOException) when (!force && File.Exists(outPath))
        {
            stderr.WriteLine($"ERROR: Output file already exists: {displayName} (use --force to overwrite)");
            return 2;
        }
        catch (Exception)
        {
            stderr.WriteLine($"ERROR: Failed to write output file: {displayName}");
            return 2;
        }
    }

    private static int RunAnalyze(string[] args, TextWriter stdout, TextWriter stderr)
    {
        string? inputPath = null;
        double minTailSec = 0.0;
        bool hasMinTail = false;
        bool jsonOutput = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--min-tail")
            {
                if (hasMinTail || i + 1 >= args.Length)
                {
                    return InvalidArgs(stderr, "Missing or duplicate --min-tail option.");
                }

                string raw = args[++i];
                if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out minTailSec) ||
                    double.IsNaN(minTailSec) || double.IsInfinity(minTailSec) || minTailSec < 0.0)
                {
                    return InvalidArgs(stderr, "Invalid --min-tail value.");
                }

                hasMinTail = true;
            }
            else if (arg == "--json")
            {
                if (jsonOutput)
                {
                    return InvalidArgs(stderr, "Duplicate --json option.");
                }

                jsonOutput = true;
            }
            else if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                return InvalidArgs(stderr, "Unknown option for analyze.");
            }
            else
            {
                if (inputPath is not null)
                {
                    return InvalidArgs(stderr, "Multiple input files specified.");
                }

                inputPath = arg;
            }
        }

        if (string.IsNullOrWhiteSpace(inputPath))
        {
            return InvalidArgs(stderr, "Input file is required.");
        }

        string displayName = SafeFileName(inputPath);

        WavAudioData wav;
        try
        {
            wav = WavFile.ReadFile(inputPath);
        }
        catch (WavReadException ex)
        {
            WriteErrorOutput(ex.ErrorCode, displayName, jsonOutput, stdout, stderr);
            return 2;
        }
        catch (Exception)
        {
            WriteErrorOutput(WavErrorCodes.BadWav, displayName, jsonOutput, stdout, stderr);
            return 2;
        }

        AnalysisResult result = TestToneAnalyzer.Analyze(wav.Channels, wav.SampleRate, minTailSec);

        if (jsonOutput)
        {
            var payload = new JsonOutput(
                Schema: 1,
                Result: result.Passed ? "pass" : "fail",
                Error: null,
                SampleRate: result.SampleRate,
                Channels: result.Channels.Select(c => new JsonChannel(
                    Codes: c.Codes,
                    LevelDbfs: Math.Round(c.LevelDbfs, 1),
                    QuietDb: c.QuietDb.HasValue ? Math.Round(c.QuietDb.Value, 1) : null,
                    GapMs: c.GapMs,
                    TailSec: c.TailSec.HasValue ? Math.Round(c.TailSec.Value, 3) : null,
                    Segments: c.Segments.Select(s => new JsonSegment(
                        StartMs: s.StartMs,
                        LengthMs: s.LengthMs,
                        FrequencyHz: s.FrequencyHz.HasValue ? Math.Round(s.FrequencyHz.Value, 2) : null,
                        ResidualDb: s.ResidualDb.HasValue ? Math.Round(s.ResidualDb.Value, 1) : null
                    )).ToArray()
                )).ToArray());

            stdout.WriteLine(JsonSerializer.Serialize(payload, JsonOptions));
        }
        else
        {
            stdout.WriteLine($"Result: {(result.Passed ? "PASS" : "FAIL")} ({displayName}, {result.SampleRate} Hz, {result.Channels.Count} ch)");
            for (int i = 0; i < result.Channels.Count; i++)
            {
                ChannelAnalysis ch = result.Channels[i];
                string codeText = ch.Codes.Count == 0 ? "OK" : string.Join(", ", ch.Codes);
                stdout.WriteLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "  ch{0}: {1} (level={2:F1} dBFS, quiet={3}, gap={4}, tail={5})",
                    i + 1,
                    codeText,
                    ch.LevelDbfs,
                    ch.QuietDb.HasValue ? $"{ch.QuietDb.Value:F1} dB" : "n/a",
                    ch.GapMs.HasValue ? $"{ch.GapMs.Value} ms" : "n/a",
                    ch.TailSec.HasValue ? $"{ch.TailSec.Value:F3} s" : "n/a"));
            }
        }

        return result.Passed ? 0 : 1;
    }

    private static void WriteErrorOutput(
        string errorCode,
        string displayName,
        bool jsonOutput,
        TextWriter stdout,
        TextWriter stderr)
    {
        if (jsonOutput)
        {
            var payload = new JsonOutput(
                Schema: 1,
                Result: "error",
                Error: errorCode,
                SampleRate: null,
                Channels: Array.Empty<JsonChannel>());
            stdout.WriteLine(JsonSerializer.Serialize(payload, JsonOptions));
        }
        else
        {
            stderr.WriteLine($"ERROR: {errorCode} ({displayName})");
        }
    }

    private static int InvalidArgs(TextWriter stderr, string message)
    {
        stderr.WriteLine($"ERROR: {message}");
        WriteUsage(stderr);
        return 2;
    }

    private static void WriteUsage(TextWriter writer)
    {
        writer.WriteLine("Usage:");
        writer.WriteLine("  hwtone generate --out <file> [--force]");
        writer.WriteLine("  hwtone analyze <file> [--min-tail <sec>] [--json]");
    }

    private static string SafeFileName(string path)
    {
        string name = Path.GetFileName(path);
        return string.IsNullOrEmpty(name) ? "<file>" : name;
    }

    private sealed record JsonOutput(
        int Schema,
        string Result,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error,
        int? SampleRate,
        IReadOnlyList<JsonChannel> Channels);

    private sealed record JsonChannel(
        IReadOnlyList<string> Codes,
        double LevelDbfs,
        double? QuietDb,
        int? GapMs,
        double? TailSec,
        IReadOnlyList<JsonSegment> Segments);

    private sealed record JsonSegment(
        int StartMs,
        int LengthMs,
        double? FrequencyHz,
        double? ResidualDb);
}
