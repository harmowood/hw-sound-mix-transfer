using System.Text;
using System.Threading.Channels;
using HwSoundMix.Capture;
using HwSoundMix.Recording;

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

internal readonly record struct OverrunSummaryEvent(
    DateTime Utc, int MicNumber, OverrunCounts Counts, AppMode Mode, bool Final);

internal readonly record struct RecordingFailureEvent(
    DateTime Utc, RecordingStopOutcome Outcome, RecordingFailureKind Kind, int ErrorCode, AppMode Mode);

internal sealed class DiagnosticLog : IDisposable
{
    internal const int MaxBytes = 512 * 1024;
    private readonly record struct Entry(
        FailureEvent Failure, OverrunSummaryEvent? Summary, RecordingFailureEvent? Recording = null);
    private readonly Channel<Entry> queue;
    private readonly Task writer;

    internal DiagnosticLog(string? directory = null, int capacity = 128, Action<FailureEvent>? write = null,
        Action<OverrunSummaryEvent>? writeSummary = null, Action<RecordingFailureEvent>? writeRecording = null)
    {
        queue = Channel.CreateBounded<Entry>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            AllowSynchronousContinuations = false,
            // Only TryWrite is used. Wait mode reports a full queue by returning false.
            FullMode = BoundedChannelFullMode.Wait
        });
        // A test sink replaces file output entirely, even if it observes only one event type.
        if (write is null && writeSummary is null && writeRecording is null)
        {
            write = entry => Append(directory, Format(entry));
            writeSummary = entry => Append(directory, Format(entry));
            writeRecording = entry => Append(directory, Format(entry));
        }
        writer = Task.Run(async () =>
        {
            await foreach (Entry entry in queue.Reader.ReadAllAsync())
            {
                try
                {
                    if (entry.Summary is { } summary) writeSummary?.Invoke(summary);
                    else if (entry.Recording is { } recording) writeRecording?.Invoke(recording);
                    else write?.Invoke(entry.Failure);
                }
                catch (Exception) { /* Drop this event only. */ }
            }
        });
    }

    internal bool TryRecord(FailureEvent entry) => queue.Writer.TryWrite(new(entry, null));
    internal bool TryRecord(OverrunSummaryEvent entry) => queue.Writer.TryWrite(new(default, entry));
    internal bool TryRecord(RecordingFailureEvent entry) => queue.Writer.TryWrite(new(default, null, entry));

    public void Dispose()
    {
        queue.Writer.TryComplete();
        // Never hold the controller lock or wait indefinitely for a blocked filesystem.
        try { writer.Wait(TimeSpan.FromSeconds(1)); }
        catch (AggregateException) { }
    }

    private static string Format(FailureEvent entry)
    {
        string stage = entry.MicReason == VirtualMicFailureReason.None
            ? entry.Stage.ToString() : entry.MicReason.ToString();
        return FormattableString.Invariant(
            $"{entry.Utc:O}|{entry.Target}|{entry.State}|{stage}|0x{entry.ErrorCode:X8}|{entry.Mode}\n");
    }

    private static string Format(OverrunSummaryEvent entry)
    {
        var c = entry.Counts;
        return FormattableString.Invariant(
            $"{entry.Utc:O}|VirtualMic|Overrun|{entry.MicNumber}|{c.Events}|{c.OverrunFrames}|{c.MaxEventFrames}|{c.SilenceFrames}|{entry.Mode}|{(entry.Final ? "Final" : "Poll")}\n");
    }

    private static string Format(RecordingFailureEvent entry) => FormattableString.Invariant(
        $"{entry.Utc:O}|Recording|{entry.Outcome}|{entry.Kind}|0x{entry.ErrorCode:X8}|{entry.Mode}\n");

    private static void Append(string? directory, string line)
    {
        if (directory is null)
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(local)) return;
            directory = Path.Combine(local, "HwSoundMix", "logs");
        }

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
