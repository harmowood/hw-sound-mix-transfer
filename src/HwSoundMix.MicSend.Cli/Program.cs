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
            RequestStop(stop);
        }

        Console.CancelKeyPress += Cancel;
        try
        {
            return Run(args, port => new MicSender(port), Console.Out, stop.Token);
        }
        finally
        {
            Console.CancelKeyPress -= Cancel;
        }
    }

    internal static void RequestStop(CancellationTokenSource stop)
    {
        try
        {
            stop.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 解除前に呼ばれたハンドラーが、送信終了後に実行された。
        }
    }

    internal static int Run(string[] args, Func<MicPort, MicSender> createSender, TextWriter output, CancellationToken token = default)
    {
        var result = Execute(args, createSender, token, out bool json);
        if (json)
        {
            output.WriteLine(JsonSerializer.Serialize(new
            {
                schema = 1,
                result = result.Error is null ? "ok" : "error",
                error = result.Error,
                sentFrames = result.SentFrames,
                silenceFrames = result.SilenceFrames,
                overrunFrames = result.OverrunFrames,
                overrun = result.Overrun
            }, JsonSerializerOptions.Web));
        }
        else if (result.ExitCode == 2)
        {
            output.WriteLine("USAGE: hwmicsend [--mic 1|2] [--delay 0-60] [--wait 1-600] [--repeat 1-100] [--json]");
        }
        else
        {
            output.WriteLine($"{result.Error ?? "OK"} sentFrames={result.SentFrames} " +
                $"silenceFrames={result.SilenceFrames} overrunFrames={result.OverrunFrames}");
        }
        return result.ExitCode;
    }

    private static SendResult Execute(string[] args, Func<MicPort, MicSender> createSender, CancellationToken token, out bool json)
    {
        var seen = new HashSet<string>();
        bool valid = true;
        MicPort port = MicPort.Mic1;
        int delay = 3, wait = 60, repeat = 1;
        for (int i = 0; i < args.Length; i++)
        {
            string option = args[i];
            if (!seen.Add(option))
                valid = false;
            if (option == "--json")
                continue;
            if (option == "--mic")
            {
                if (++i == args.Length || args[i] is not ("1" or "2"))
                    valid = false;
                else
                    port = args[i] == "1" ? MicPort.Mic1 : MicPort.Mic2;
                continue;
            }
            if (option is not ("--delay" or "--wait" or "--repeat") || ++i == args.Length ||
                !int.TryParse(args[i], NumberStyles.None, CultureInfo.InvariantCulture, out int value))
            {
                valid = false;
                continue;
            }
            switch (option)
            {
                case "--delay": delay = value; break;
                case "--wait": wait = value; break;
                case "--repeat": repeat = value; break;
            }
        }
        json = seen.Contains("--json");
        return valid && MicSender.ValidOptions(delay, wait, repeat)
            ? createSender(port).Send(delay, wait, repeat, token)
            : new(2, "USAGE");
    }
}
