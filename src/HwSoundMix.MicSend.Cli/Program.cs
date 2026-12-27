using System.Globalization;
using System.Text.Json;
using HwSoundMix.MicLink;

namespace HwSoundMix.MicSend.Cli;

internal static class Program
{
    public static int Main(string[] args)
    {
        using var stop = new CancellationTokenSource();
        void Cancel(object? sender, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            stop.Cancel();
        }

        Console.CancelKeyPress += Cancel;
        try
        {
            return Run(args, new MicSender(), Console.Out, stop.Token);
        }
        finally
        {
            Console.CancelKeyPress -= Cancel;
        }
    }

    internal static int Run(string[] args, MicSender sender, TextWriter output, CancellationToken token = default)
    {
        var result = Execute(args, sender, token);
        if (args.Contains("--json"))
        {
            output.WriteLine(JsonSerializer.Serialize(new
            {
                schema = 1,
                result = result.Error is null ? "ok" : "error",
                error = result.Error,
                sentFrames = result.SentFrames,
                silenceFrames = result.SilenceFrames,
                overrunFrames = result.OverrunFrames
            }));
        }
        else if (result.ExitCode == 2)
        {
            output.WriteLine("USAGE: hwmicsend [--delay 0-60] [--wait 1-600] [--repeat 1-100] [--json]");
        }
        else
        {
            output.WriteLine($"{result.Error ?? "OK"} sentFrames={result.SentFrames} " +
                $"silenceFrames={result.SilenceFrames} overrunFrames={result.OverrunFrames}");
        }
        return result.ExitCode;
    }

    private static SendResult Execute(string[] args, MicSender sender, CancellationToken token)
    {
        var seen = new HashSet<string>();
        int delay = 3, wait = 60, repeat = 1;
        for (int i = 0; i < args.Length; i++)
        {
            string option = args[i];
            if (!seen.Add(option))
                return new(2, "USAGE");
            if (option == "--json")
                continue;
            if (++i == args.Length || !int.TryParse(args[i], NumberStyles.None, CultureInfo.InvariantCulture, out int value))
                return new(2, "USAGE");
            switch (option)
            {
                case "--delay": delay = value; break;
                case "--wait": wait = value; break;
                case "--repeat": repeat = value; break;
                default: return new(2, "USAGE");
            }
        }
        return sender.Send(delay, wait, repeat, token);
    }
}
