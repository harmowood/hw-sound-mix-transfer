using System.Globalization;
using System.Text.Json;

namespace HwSoundMix.TestTone.Cli;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static int Main(string[] args) => Run(args, Console.Out, Console.Error);

    internal static int Run(string[] args, TextWriter output, TextWriter error)
    {
        if (args is ["generate", "--out", var destination])
            return Generate(destination, false, error);
        if (args is ["generate", "--out", var overwriteDestination, "--force"])
            return Generate(overwriteDestination, true, error);

        if (args.Length >= 2 && args[0] == "analyze" && !args[1].StartsWith("--", StringComparison.Ordinal))
        {
            if (ParseAnalyzeOptions(args.AsSpan(2), out double minTail, out bool json))
                return Analyze(args[1], minTail, json, output, error);
        }

        error.WriteLine("hwtone generate --out <file> [--force]");
        error.WriteLine("hwtone analyze <file> [--min-tail <seconds>] [--json]");
        return 2;
    }

    private static bool ParseAnalyzeOptions(ReadOnlySpan<string> args, out double minTail, out bool json)
    {
        minTail = 0;
        json = false;
        bool hasTail = false;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--json" when !json:
                    json = true;
                    break;
                case "--min-tail" when !hasTail && i + 1 < args.Length:
                    if (!double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out minTail) ||
                        !double.IsFinite(minTail) || minTail < 0)
                        return false;
                    hasTail = true;
                    break;
                default:
                    return false;
            }
        }
        return true;
    }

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

    private static int Analyze(string path, double minTail, bool json, TextWriter output, TextWriter error)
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
            .Select(channel => ToneAnalyzer.Analyze(channel, wave.SampleRate, minTail)).ToArray();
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
                IReadOnlyList<string> codes = channels[i].Codes;
                output.WriteLine($"Channel {i + 1}: {(codes.Count == 0 ? "pass" : string.Join(", ", codes))}");
            }
        }
        return passed ? 0 : 1;
    }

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
