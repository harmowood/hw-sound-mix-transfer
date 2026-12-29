using System.Text;
using System.Text.Json;

namespace HwSoundMix.App.Core;

public enum ThemePreference
{
    System,
    Light,
    Dark
}

public sealed record AppSettingsData(ThemePreference Theme)
{
    public static AppSettingsData Default => new(ThemePreference.System);
}

public interface IAppSettingsStore
{
    AppSettingsData Load();
    void Save(AppSettingsData settings);
}

public static class AppSettingsSerializer
{
    public const int CurrentVersion = 1;

    public static string Serialize(AppSettingsData settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        string themeToken = settings.Theme switch
        {
            ThemePreference.Light => "light",
            ThemePreference.Dark => "dark",
            _ => "system"
        };

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", CurrentVersion);
            writer.WriteString("theme", themeToken);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public static AppSettingsData DeserializeOrDefault(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return AppSettingsData.Default;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return AppSettingsData.Default;

            if (!doc.RootElement.TryGetProperty("version", out JsonElement verEl) ||
                verEl.ValueKind != JsonValueKind.Number ||
                !verEl.TryGetInt32(out int version) ||
                version != CurrentVersion)
            {
                return AppSettingsData.Default;
            }

            if (!doc.RootElement.TryGetProperty("theme", out JsonElement themeEl) ||
                themeEl.ValueKind != JsonValueKind.String)
            {
                return AppSettingsData.Default;
            }

            string? raw = themeEl.GetString();
            if (string.Equals(raw, "system", StringComparison.OrdinalIgnoreCase))
                return new AppSettingsData(ThemePreference.System);
            if (string.Equals(raw, "light", StringComparison.OrdinalIgnoreCase))
                return new AppSettingsData(ThemePreference.Light);
            if (string.Equals(raw, "dark", StringComparison.OrdinalIgnoreCase))
                return new AppSettingsData(ThemePreference.Dark);

            return AppSettingsData.Default;
        }
        catch
        {
            return AppSettingsData.Default;
        }
    }
}

public sealed class LocalFileAppSettingsStore : IAppSettingsStore
{
    private readonly string filePath;

    public string FilePath => filePath;

    public LocalFileAppSettingsStore(string? filePath = null)
    {
        this.filePath = filePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HwSoundMix",
            "settings.json");
    }

    public AppSettingsData Load()
    {
        try
        {
            if (!File.Exists(filePath))
                return AppSettingsData.Default;

            string json = File.ReadAllText(filePath, Encoding.UTF8);
            return AppSettingsSerializer.DeserializeOrDefault(json);
        }
        catch
        {
            return AppSettingsData.Default;
        }
    }

    public void Save(AppSettingsData settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        string? directoryPath = Path.GetDirectoryName(filePath);
        if (string.IsNullOrWhiteSpace(directoryPath))
            throw new InvalidOperationException("Settings file directory could not be determined.");

        Directory.CreateDirectory(directoryPath);
        string json = AppSettingsSerializer.Serialize(settings);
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

            File.Move(tempPath, filePath, overwrite: true);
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
}
