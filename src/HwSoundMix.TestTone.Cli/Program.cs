using HwSoundMix.TestTone.Cli;

try
{
    return CliRunner.Run(args, Console.Out, Console.Error);
}
catch (Exception)
{
    Console.Error.WriteLine("ERROR: Unexpected error.");
    return 2;
}
