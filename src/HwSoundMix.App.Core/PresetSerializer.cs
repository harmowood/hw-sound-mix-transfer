using System.Text.Json;
using System.Text.Json.Serialization;
using HwSoundMix.Mixing;

namespace HwSoundMix.App.Core;

internal sealed record PresetData(
    string Name,
    bool AutoReduce,
    IReadOnlyList<PresetSourceData> Sources,
    IReadOnlyList<PresetDestinationData> Destinations,
    IReadOnlyList<PresetCellData> Cells);

internal sealed record PresetSourceData(
    string Name,
    SourceKind Kind,
    bool RowMuted,
    string? MicrophoneId,
    string? AppExeName);

internal sealed record PresetDestinationData(
    string Name,
    DestinationKind Kind,
    bool ColumnMuted,
    string? DeviceId,
    int? TargetAppSourceIndex);

internal sealed record PresetCellData(
    int SourceIndex,
    int DestinationIndex,
    int VolumePercent,
    bool Muted,
    bool Locked);

internal static class PresetSerializer
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string Serialize(PresetData preset)
    {
        var sanitizedSources = new PresetSourceData[preset.Sources.Count];
        for (int i = 0; i < preset.Sources.Count; i++)
        {
            PresetSourceData s = preset.Sources[i];
            if (s.Kind == SourceKind.App)
            {
                string? cleanExe = ExtractFileNameOnly(s.AppExeName);
                string cleanName = ExtractFileNameOnly(s.Name) ?? cleanExe ?? s.Name;
                sanitizedSources[i] = s with { Name = cleanName, MicrophoneId = null, AppExeName = cleanExe };
            }
            else
            {
                sanitizedSources[i] = s with { AppExeName = null };
            }
        }

        var dto = new PresetDto
        {
            Version = 1,
            Name = preset.Name,
            AutoReduce = preset.AutoReduce,
            Sources = sanitizedSources.Select(s => new PresetSourceDto
            {
                Name = s.Name,
                Kind = s.Kind,
                RowMuted = s.RowMuted,
                MicrophoneId = s.MicrophoneId,
                AppExeName = s.AppExeName
            }).ToArray(),
            Destinations = preset.Destinations.Select(d => new PresetDestinationDto
            {
                Name = d.Name,
                Kind = d.Kind,
                ColumnMuted = d.ColumnMuted,
                DeviceId = d.DeviceId,
                TargetAppSourceIndex = d.TargetAppSourceIndex
            }).ToArray(),
            Cells = preset.Cells.Select(c => new PresetCellDto
            {
                SourceIndex = c.SourceIndex,
                DestinationIndex = c.DestinationIndex,
                VolumePercent = c.VolumePercent,
                Muted = c.Muted,
                Locked = c.Locked
            }).ToArray()
        };

        return JsonSerializer.Serialize(dto, SerializerOptions);
    }

    public static bool TryDeserialize(string json, out PresetData? preset, out string? error)
    {
        preset = null;
        error = null;

        if (string.IsNullOrWhiteSpace(json))
        {
            error = "プリセットが空です。";
            return false;
        }

        PresetDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<PresetDto>(json, SerializerOptions);
        }
        catch (JsonException)
        {
            error = "プリセットの形式が正しくありません。";
            return false;
        }

        if (dto is null)
        {
            error = "プリセットを読み込めませんでした。";
            return false;
        }

        if (dto.Version != 1 || dto.AutoReduce is null || string.IsNullOrWhiteSpace(dto.Name))
        {
            error = "プリセットの内容が正しくありません。";
            return false;
        }

        if (dto.Sources is null || dto.Destinations is null || dto.Cells is null)
        {
            error = "プリセットの項目が足りません。";
            return false;
        }

        if (dto.Sources.Length > MixFormat.MaxSources || dto.Destinations.Length > MixFormat.MaxOutputs)
        {
            error = "プリセットの音源または送り先の数が上限を超えています。";
            return false;
        }

        var sources = new List<PresetSourceData>(dto.Sources.Length);
        var seenMics = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (PresetSourceDto? s in dto.Sources)
        {
            if (s is null || string.IsNullOrWhiteSpace(s.Name) ||
                s.Kind is not { } kind || !Enum.IsDefined(kind) ||
                s.RowMuted is not { } rowMuted)
            {
                error = "プリセットの音源の情報が正しくありません。";
                return false;
            }

            if (kind == SourceKind.Microphone)
            {
                if (s.AppExeName is not null)
                {
                    error = "プリセットの音源の情報が矛盾しています。";
                    return false;
                }

                if (!string.IsNullOrWhiteSpace(s.MicrophoneId) && !seenMics.Add(s.MicrophoneId))
                {
                    error = "プリセットに同じマイクが重複しています。";
                    return false;
                }

                sources.Add(new PresetSourceData(s.Name, SourceKind.Microphone, rowMuted, s.MicrophoneId, null));
            }
            else
            {
                if (s.MicrophoneId is not null)
                {
                    error = "プリセットの音源の情報が矛盾しています。";
                    return false;
                }

                if (s.AppExeName is not null &&
                    (s.AppExeName.Contains('\\') || s.AppExeName.Contains('/')))
                {
                    error = "プリセットのアプリ名にフォルダーが含まれています。";
                    return false;
                }

                sources.Add(new PresetSourceData(s.Name, SourceKind.App, rowMuted, null, s.AppExeName));
            }
        }

        var destinations = new List<PresetDestinationData>(dto.Destinations.Length);
        var seenVmics = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int earCount = 0;

        foreach (PresetDestinationDto? d in dto.Destinations)
        {
            if (d is null || string.IsNullOrWhiteSpace(d.Name) ||
                d.Kind is not { } kind || !Enum.IsDefined(kind) ||
                d.ColumnMuted is not { } columnMuted)
            {
                error = "プリセットの送り先の情報が正しくありません。";
                return false;
            }

            if (kind == DestinationKind.Ear)
            {
                earCount++;
                if (earCount > 1 || d.TargetAppSourceIndex is not null)
                {
                    error = "プリセットの「モニター出力」の設定が正しくありません。";
                    return false;
                }
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(d.DeviceId) && !seenVmics.Add(d.DeviceId))
                {
                    error = "プリセットに同じ仮想マイクが重複しています。";
                    return false;
                }

                if (d.TargetAppSourceIndex is int idx)
                {
                    if (idx < 0 || idx >= sources.Count || sources[idx].Kind != SourceKind.App)
                    {
                        error = "プリセットの「相手のアプリ」の指定が正しくありません。";
                        return false;
                    }
                }
            }

            destinations.Add(new PresetDestinationData(d.Name, kind, columnMuted, d.DeviceId, d.TargetAppSourceIndex));
        }

        var cells = new List<PresetCellData>(dto.Cells.Length);
        var seenCells = new HashSet<(int, int)>();

        foreach (PresetCellDto? c in dto.Cells)
        {
            if (c is null ||
                c.SourceIndex is not { } sourceIndex ||
                c.DestinationIndex is not { } destinationIndex ||
                c.VolumePercent is not { } volumePercent ||
                c.Muted is not { } muted ||
                c.Locked is not { } locked)
            {
                error = "プリセットのマスの情報が正しくありません。";
                return false;
            }

            if (sourceIndex < 0 || sourceIndex >= sources.Count ||
                destinationIndex < 0 || destinationIndex >= destinations.Count)
            {
                error = "プリセットのマスの位置が範囲外です。";
                return false;
            }

            if (volumePercent < 0 || volumePercent > 200 || volumePercent % 5 != 0)
            {
                error = "プリセットの音量が範囲外です。";
                return false;
            }

            if (!seenCells.Add((sourceIndex, destinationIndex)))
            {
                error = "プリセットのマスの情報が重複しています。";
                return false;
            }

            cells.Add(new PresetCellData(sourceIndex, destinationIndex, volumePercent, muted, locked));
        }

        if (cells.Count != sources.Count * destinations.Count)
        {
            error = "プリセットのマスの数が不足しています。";
            return false;
        }

        preset = new PresetData(dto.Name, dto.AutoReduce.Value, sources, destinations, cells);
        return true;
    }

    internal static string? ExtractFileNameOnly(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        int sep = value.LastIndexOfAny(['\\', '/']);
        return sep >= 0 ? value[(sep + 1)..] : value;
    }

    private sealed class PresetDto
    {
        public int? Version { get; set; }
        public string? Name { get; set; }
        public bool? AutoReduce { get; set; }
        public PresetSourceDto?[]? Sources { get; set; }
        public PresetDestinationDto?[]? Destinations { get; set; }
        public PresetCellDto?[]? Cells { get; set; }
    }

    private sealed class PresetSourceDto
    {
        public string? Name { get; set; }
        public SourceKind? Kind { get; set; }
        public bool? RowMuted { get; set; }
        public string? MicrophoneId { get; set; }
        public string? AppExeName { get; set; }
    }

    private sealed class PresetDestinationDto
    {
        public string? Name { get; set; }
        public DestinationKind? Kind { get; set; }
        public bool? ColumnMuted { get; set; }
        public string? DeviceId { get; set; }
        public int? TargetAppSourceIndex { get; set; }
    }

    private sealed class PresetCellDto
    {
        public int? SourceIndex { get; set; }
        public int? DestinationIndex { get; set; }
        public int? VolumePercent { get; set; }
        public bool? Muted { get; set; }
        public bool? Locked { get; set; }
    }
}
