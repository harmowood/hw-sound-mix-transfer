using HwSoundMix.MicLink;

namespace HwSoundMix.App.Core;

public enum DosDeviceQueryStatus
{
    NotFound,
    Found,
    Failed
}

public readonly record struct DosDeviceQueryResult(
    DosDeviceQueryStatus Status,
    string? FirstTarget = null,
    int ErrorCode = 0);

public interface IDosDeviceQuery
{
    DosDeviceQueryResult Query(string deviceName);
}

public readonly record struct PlaybackEndpointCandidate(string? Id, string? FriendlyName);

public sealed class DestinationCatalogException : Exception
{
    public int ErrorCode { get; }

    public DestinationCatalogException(string message, int errorCode = 0, Exception? innerException = null)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
    }
}

public static class DestinationValidator
{
    public const string VirtualMicDeviceId = "HwSoundMixMic1";
    public const string VirtualMicDosTarget = @"\Device\HwSoundMixMic1";
    public const string VirtualMicDisplayName = "HW Mix Mic 1";

    internal sealed record VirtualMic(string Id, string Target, string Name, MicPort Port);

    internal static readonly IReadOnlyList<VirtualMic> VirtualMics =
    [
        new(VirtualMicDeviceId, VirtualMicDosTarget, VirtualMicDisplayName, MicPort.Mic1),
        new("HwSoundMixMic2", @"\Device\HwSoundMixMic2", "HW Mix Mic 2", MicPort.Mic2)
    ];

    internal static VirtualMic? ResolveVirtualMic(string? id) =>
        VirtualMics.FirstOrDefault(mic => string.Equals(mic.Id, id, StringComparison.OrdinalIgnoreCase));

    public const string VirtualMicNotFoundMessage = "仮想マイクが見つかりません。モニター出力だけで確認できます";
    public const string VirtualMicQueryFailedMessage = "仮想マイクの一覧を取得できませんでした";
    public const string EarOverlapAdvisoryPrefix =
        "同じ音が二重に聞こえますか？ 元のアプリが同じヘッドホンで鳴っているときは、";
    public const string EarOverlapAdvisorySuffix =
        "を解除し、そのアプリの「モニター出力」のマスをミュートしてください。相手への音は変わりません。ミキサーで調整した音だけを聴くには、元のアプリの再生先を、音が外に出ない別の機器に変更してください。";
    public const string EarOverlapAdvisoryText =
        EarOverlapAdvisoryPrefix + "リスニングボタン" + EarOverlapAdvisorySuffix;

    public static bool IsValidDeviceId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id.IndexOf('\0') < 0;

    public static bool IsValidVirtualMicId(string? id) =>
        ResolveVirtualMic(id) is not null;

    public static bool IsLegacyOrDemoDestinationId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return false;

        ReadOnlySpan<char> span = id.AsSpan().Trim();
        return span.StartsWith("placeholder-", StringComparison.OrdinalIgnoreCase) ||
               span.StartsWith("demo-", StringComparison.OrdinalIgnoreCase);
    }

    public static OutputDeviceInfo? MatchPresetDestination(
        DestinationKind kind,
        string? savedDeviceId,
        IReadOnlyList<OutputDeviceInfo> candidates)
    {
        if (!IsValidDeviceId(savedDeviceId) ||
            IsLegacyOrDemoDestinationId(savedDeviceId) ||
            candidates.Count == 0)
        {
            return null;
        }

        OutputDeviceInfo? matched = null;
        for (int i = 0; i < candidates.Count; i++)
        {
            OutputDeviceInfo candidate = candidates[i];
            if (candidate.Kind != kind || !IsValidDeviceId(candidate.Id))
                continue;

            if (!string.Equals(candidate.Id, savedDeviceId, StringComparison.OrdinalIgnoreCase))
                continue;

            if (matched is not null)
                return null; // Multiple matches (including mixed real and placeholder) -> do not open.

            matched = candidate;
        }

        if (matched is null || matched.IsPlaceholder || IsLegacyOrDemoDestinationId(matched.Id))
            return null;

        return matched;
    }

    public static string? ParseFirstDosTarget(ReadOnlySpan<char> multiSzBuffer)
    {
        if (multiSzBuffer.IsEmpty)
            return null;

        int nul = multiSzBuffer.IndexOf('\0');
        ReadOnlySpan<char> first = nul >= 0 ? multiSzBuffer.Slice(0, nul) : multiSzBuffer;
        return first.IsEmpty ? null : first.ToString();
    }
}

public static class DestinationCatalogBuilder
{
    private const int DisambiguationSuffixLength = 6;

    public static IReadOnlyList<OutputDeviceInfo> BuildPlaybackDevices(
        IEnumerable<PlaybackEndpointCandidate> rawEndpoints)
    {
        ArgumentNullException.ThrowIfNull(rawEndpoints);

        var valid = new List<(string Id, string BaseName)>();
        var nameCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (PlaybackEndpointCandidate endpoint in rawEndpoints)
        {
            if (!DestinationValidator.IsValidDeviceId(endpoint.Id))
                continue;

            string id = endpoint.Id!;
            string baseName = string.IsNullOrWhiteSpace(endpoint.FriendlyName)
                ? id
                : endpoint.FriendlyName.Trim();

            valid.Add((id, baseName));
            nameCounts[baseName] = nameCounts.GetValueOrDefault(baseName) + 1;
        }

        if (valid.Count == 0)
            return [];

        var seenIndices = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var result = new List<OutputDeviceInfo>(valid.Count);

        foreach ((string id, string baseName) in valid)
        {
            string displayName = baseName;
            if (nameCounts[baseName] > 1)
            {
                int index = seenIndices.GetValueOrDefault(baseName) + 1;
                seenIndices[baseName] = index;
                string suffix = id.Length <= DisambiguationSuffixLength
                    ? id
                    : id[^DisambiguationSuffixLength..];
                displayName = $"{baseName} ({index}・…{suffix})";
            }

            result.Add(new OutputDeviceInfo(id, displayName, DestinationKind.Ear, IsPlaceholder: false));
        }

        return result;
    }

    public static IReadOnlyList<OutputDeviceInfo> BuildVirtualMics(DosDeviceQueryResult queryResult) =>
        BuildVirtualMics(id => id == DestinationValidator.VirtualMicDeviceId ? queryResult : default);

    internal static IReadOnlyList<OutputDeviceInfo> BuildVirtualMics(Func<string, DosDeviceQueryResult> query)
    {
        var devices = new List<OutputDeviceInfo>();
        int? error = null;
        foreach (var mic in DestinationValidator.VirtualMics)
        {
            DosDeviceQueryResult result = query(mic.Id);
            if (result.Status == DosDeviceQueryStatus.NotFound)
                continue;
            if (result.Status == DosDeviceQueryStatus.Found && result.FirstTarget == mic.Target)
                devices.Add(new OutputDeviceInfo(mic.Id, mic.Name, DestinationKind.VirtualMic, IsPlaceholder: false));
            else
                error ??= result.ErrorCode;
        }

        if (devices.Count == 0 && error.HasValue)
            throw new DestinationCatalogException(DestinationValidator.VirtualMicQueryFailedMessage, error.Value);
        return devices;
    }
}

public sealed class LiveDestinationCatalog : IDestinationCatalog
{
    private readonly Func<IReadOnlyList<PlaybackEndpointCandidate>> enumeratePlayback;
    private readonly IDosDeviceQuery dosQuery;

    public LiveDestinationCatalog(
        Func<IReadOnlyList<PlaybackEndpointCandidate>> enumeratePlayback,
        IDosDeviceQuery dosQuery)
    {
        this.enumeratePlayback = enumeratePlayback ?? throw new ArgumentNullException(nameof(enumeratePlayback));
        this.dosQuery = dosQuery ?? throw new ArgumentNullException(nameof(dosQuery));
    }

    public IReadOnlyList<OutputDeviceInfo> GetVirtualMics()
        => DestinationCatalogBuilder.BuildVirtualMics(dosQuery.Query);

    public IReadOnlyList<OutputDeviceInfo> GetPlaybackDevices()
    {
        IReadOnlyList<PlaybackEndpointCandidate> raw = enumeratePlayback();
        return DestinationCatalogBuilder.BuildPlaybackDevices(raw);
    }
}
