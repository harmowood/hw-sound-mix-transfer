namespace HwSoundMix.App.Core;

public sealed class WindowsDestinationCatalog : IDestinationCatalog
{
    private readonly LiveDestinationCatalog inner;

    public WindowsDestinationCatalog()
        : this(WindowsPlaybackEnumerator.EnumerateActivePlaybackEndpoints, new WindowsDosDeviceQuery())
    {
    }

    internal WindowsDestinationCatalog(
        Func<IReadOnlyList<PlaybackEndpointCandidate>> enumeratePlayback,
        IDosDeviceQuery dosQuery)
    {
        inner = new LiveDestinationCatalog(enumeratePlayback, dosQuery);
    }

    public IReadOnlyList<OutputDeviceInfo> GetVirtualMics() => inner.GetVirtualMics();

    public IReadOnlyList<OutputDeviceInfo> GetPlaybackDevices() => inner.GetPlaybackDevices();
}

public sealed class WindowsOutputFactory : IOutputFactory
{
    private readonly IDosDeviceQuery dosQuery;

    public WindowsOutputFactory()
        : this(new WindowsDosDeviceQuery())
    {
    }

    internal WindowsOutputFactory(IDosDeviceQuery dosQuery)
    {
        this.dosQuery = dosQuery ?? throw new ArgumentNullException(nameof(dosQuery));
    }

    public IOutputHandle CreateVirtualMic(string deviceId) =>
        new VirtualMicOutput(deviceId, dosQuery: dosQuery);

    public IOutputHandle CreateEar(string deviceId) =>
        new EarOutput(deviceId);
}
