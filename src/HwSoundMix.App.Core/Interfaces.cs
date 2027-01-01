using System.Diagnostics;
using System.Text;
using HwSoundMix.Capture;
using HwSoundMix.Mixing;

namespace HwSoundMix.App.Core;

public interface IClock
{
    long Frequency { get; }
    long GetTimestamp();
}

public sealed class SystemClock : IClock
{
    public long Frequency => Stopwatch.Frequency;
    public long GetTimestamp() => Stopwatch.GetTimestamp();
}

public interface ICaptureHandle : IDisposable
{
    AudioQueue Queue { get; }
    CaptureStatus Status { get; }
    void Start();
    void Stop();
    void StopQueue() => Queue.Stop();
}

public interface ICaptureFactory
{
    ICaptureHandle CreateForMicrophone(string deviceId);
    ICaptureHandle CreateForApp(ProcessKey appKey);
}

public interface IOutputHandle : IDisposable
{
    AudioQueue Queue { get; }
    CaptureStatus Status { get; }
    bool IsPlaceholder { get; }
    void Start(ITransferPermit permit);
    StopResult Stop();
}

public interface IOutputFactory
{
    IOutputHandle CreateVirtualMic(string deviceId);
    IOutputHandle CreateEar(string deviceId);
}

public interface ISourceCatalog
{
    bool SupportsApps { get; }
    IReadOnlyList<Microphone> GetMicrophones();
    IReadOnlyList<PlayingApp> GetApps();
    ProcessRelation GetProcessRelation(ProcessKey first, ProcessKey second);
}

public interface IDestinationCatalog
{
    IReadOnlyList<OutputDeviceInfo> GetVirtualMics();
    IReadOnlyList<OutputDeviceInfo> GetPlaybackDevices();
}

public interface IPresetStore
{
    IReadOnlyList<string> ListNames();
    string? ReadJson(string name);
    void WriteJsonAtomic(string name, string json);
    void Delete(string name);
}

public sealed class RealCaptureHandle : ICaptureHandle
{
    private readonly AudioCapture inner;

    public RealCaptureHandle(AudioCapture inner)
    {
        this.inner = inner;
    }

    public AudioQueue Queue => inner.Queue;
    public CaptureStatus Status => inner.Status;
    public void Start() => inner.Start();
    public void Stop() => inner.Stop();
    public void Dispose() => inner.Dispose();
}

public sealed class RealCaptureFactory : ICaptureFactory
{
    public ICaptureHandle CreateForMicrophone(string deviceId) =>
        new RealCaptureHandle(AudioCapture.ForMicrophone(deviceId));

    public ICaptureHandle CreateForApp(ProcessKey appKey) =>
        new RealCaptureHandle(AudioCapture.ForApp(appKey));
}

public sealed class RealSourceCatalog : ISourceCatalog
{
    public bool SupportsApps => CaptureSources.SupportsApps;
    public IReadOnlyList<Microphone> GetMicrophones() => CaptureSources.GetMicrophones();
    public IReadOnlyList<PlayingApp> GetApps() => CaptureSources.GetApps();
    public ProcessRelation GetProcessRelation(ProcessKey first, ProcessKey second) =>
        CaptureSources.GetProcessRelation(first, second);
}

public sealed class PlaceholderOutputHandle : IOutputHandle
{
    private readonly Lock gate = new();
    private CaptureState state = CaptureState.Stopped;
    private bool disposed;

    public AudioQueue Queue { get; } = new();
    public bool IsPlaceholder => true;

    public CaptureStatus Status
    {
        get
        {
            lock (gate)
                return new CaptureStatus(state, 0, 0, 0);
        }
    }

    public void Start(ITransferPermit permit)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            state = CaptureState.Running;
        }
    }

    public StopResult Stop()
    {
        lock (gate) state = CaptureState.Stopped;
        return StopResult.Success;
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            state = CaptureState.Stopped;
            disposed = true;
        }
    }
}

public sealed class PlaceholderOutputFactory : IOutputFactory
{
    public IOutputHandle CreateVirtualMic(string deviceId) => new PlaceholderOutputHandle();
    public IOutputHandle CreateEar(string deviceId) => new PlaceholderOutputHandle();
}

public sealed class PlaceholderDestinationCatalog : IDestinationCatalog
{
    public IReadOnlyList<OutputDeviceInfo> GetVirtualMics() =>
    [
        new OutputDeviceInfo("placeholder-vmic-1", "仮の仮想マイク 1（音は送られません）", DestinationKind.VirtualMic, IsPlaceholder: true),
        new OutputDeviceInfo("placeholder-vmic-2", "仮の仮想マイク 2（音は送られません）", DestinationKind.VirtualMic, IsPlaceholder: true)
    ];

    public IReadOnlyList<OutputDeviceInfo> GetPlaybackDevices() =>
    [
        new OutputDeviceInfo("placeholder-ear-1", "仮のモニター出力（音は鳴りません）", DestinationKind.Ear, IsPlaceholder: true)
    ];
}

public sealed class LocalFilePresetStore : IPresetStore
{
    private readonly string directoryPath;

    public LocalFilePresetStore(string? directoryPath = null)
    {
        this.directoryPath = directoryPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HwSoundMix",
            "presets");
    }

    public IReadOnlyList<string> ListNames()
    {
        if (!Directory.Exists(directoryPath))
            return [];

        var names = new List<string>();
        foreach (string file in Directory.EnumerateFiles(directoryPath, "*.json"))
        {
            string baseName = Path.GetFileNameWithoutExtension(file);
            if (!string.IsNullOrWhiteSpace(baseName))
                names.Add(baseName);
        }

        names.Sort(StringComparer.OrdinalIgnoreCase);
        return names;
    }

    public string? ReadJson(string name)
    {
        string path = GetPresetPath(name);
        if (!File.Exists(path))
            return null;

        return File.ReadAllText(path, Encoding.UTF8);
    }

    public void WriteJsonAtomic(string name, string json)
    {
        Directory.CreateDirectory(directoryPath);
        string targetPath = GetPresetPath(name);
        string tempPath = Path.Combine(directoryPath, $".{Guid.NewGuid():N}.tmp");

        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                writer.Write(json);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, targetPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch
            {
                // Best-effort cleanup of temp file.
            }
        }
    }

    public void Delete(string name)
    {
        string path = GetPresetPath(name);
        if (File.Exists(path))
            File.Delete(path);
    }

    private string GetPresetPath(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Preset name must not be empty.", nameof(name));

        string trimmed = name.Trim();
        if (trimmed is "." or ".." ||
            trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            trimmed.Contains(Path.DirectorySeparatorChar) ||
            trimmed.Contains(Path.AltDirectorySeparatorChar))
        {
            throw new ArgumentException("Preset name contains invalid characters.", nameof(name));
        }

        return Path.Combine(directoryPath, trimmed + ".json");
    }
}
