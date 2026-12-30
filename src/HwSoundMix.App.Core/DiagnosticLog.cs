using System.Text;
using System.Threading.Channels;
using HwSoundMix.Capture;

namespace HwSoundMix.App.Core;

internal enum DiagnosticTarget { Ear, VirtualMic, Microphone, App }

internal enum FailureStage
{
    Exception, Open, GetState, GetBufferSize, InitialPadding, InitialFill, Start,
    WaitError, StallTimeout, GetCurrentPadding, GetBuffer, ReleaseBuffer, StopReset,
    ReleaseAll, BeforeFirstFrame, Capture, Output, Stop, PreviousOutputPending, InvalidTarget
}

// Only fixed names and numbers can cross the logging boundary.
internal readonly record struct FailureEvent(
    DateTime Utc, DiagnosticTarget Target, CaptureState State, FailureStage Stage,
    int ErrorCode, AppMode Mode, VirtualMicFailureReason MicReason = VirtualMicFailureReason.None);

internal sealed class DiagnosticLog : IDisposable
{
    internal const int MaxBytes = 512 * 1024;
    private readonly Channel<FailureEvent> queue;
    private readonly Task writer;

    internal DiagnosticLog(string? directory = null, int capacity = 128, Action<FailureEvent>? write = null)
    {
        queue = Channel.CreateBounded<FailureEvent>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            AllowSynchronousContinuations = false,
            // Only TryWrite is used. Wait mode reports a full queue by returning false.
            FullMode = BoundedChannelFullMode.Wait
        });
        write ??= entry => Append(directory, entry);
        writer = Task.Run(async () =>
        {
            await foreach (FailureEvent entry in queue.Reader.ReadAllAsync())
            {
                try { write(entry); }
                catch (Exception) { /* Drop this event and retry on the next failure. */ }
            }
        });
    }

    internal bool TryRecord(FailureEvent entry) => queue.Writer.TryWrite(entry);

    public void Dispose()
    {
        queue.Writer.TryComplete();
        // Never hold the controller lock or wait indefinitely for a blocked filesystem.
        try { writer.Wait(TimeSpan.FromSeconds(1)); }
        catch (AggregateException) { }
    }

    private static void Append(string? directory, FailureEvent entry)
    {
        if (directory is null)
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(local)) return;
            directory = Path.Combine(local, "HwSoundMix", "logs");
        }

        string stage = entry.MicReason == VirtualMicFailureReason.None
            ? entry.Stage.ToString() : entry.MicReason.ToString();
        string line = FormattableString.Invariant(
            $"{entry.Utc:O}|{entry.Target}|{entry.State}|{stage}|0x{entry.ErrorCode:X8}|{entry.Mode}\n");
        byte[] bytes = Encoding.UTF8.GetBytes(line);
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "diagnostics.log");
        using (var file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read))
        {
            if (file.Length <= MaxBytes - bytes.Length)
            {
                file.Write(bytes);
                return;
            }
        }

        File.Move(path, path + ".1", overwrite: true);
        using var next = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        next.Write(bytes);
    }
}
