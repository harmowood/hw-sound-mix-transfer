using System.Globalization;
using System.Text;

namespace HwSoundMix.Recording;

public enum RecordingTrackKind { Microphone, App }

/// <summary>音源別トラック1本。録音中は、渡すサンプルの並び順と一致する。</summary>
public sealed record RecordingTrackSpec(RecordingTrackKind Kind, string DisplayName);

internal static class RecordingNames
{
    public const string MasterFile = "00_master.wav";
    public const string PartSuffix = ".part";
    public const string MarkerFile = "session.complete.json";
    public const string MarkerTempFile = MarkerFile + ".tmp";

    private const int MaxNameLength = 40;
    private const string Fallback = "track";

    // どのOSで作ったフォルダもWindowsへ移せるよう、実行中のOSによらず同じ文字を除く。
    private const string Forbidden = "<>:\"/\\|?*";

    private static readonly HashSet<string> Reserved = new(
        new[] { "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$" }
            .Concat("123456789¹²³".SelectMany(n => new[] { $"COM{n}", $"LPT{n}" })),
        StringComparer.OrdinalIgnoreCase);

    /// <summary>全体を先頭に、音源別を渡された順に並べた確定後のファイル名。</summary>
    public static string[] BuildFileNames(IReadOnlyList<RecordingTrackSpec> tracks)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new string[tracks.Count + 1];
        names[0] = MasterFile;
        for (int i = 0; i < tracks.Count; i++)
        {
            string kind = tracks[i].Kind == RecordingTrackKind.Microphone ? "mic" : "app";
            string stem = $"{kind}_{Sanitize(tracks[i].DisplayName)}";
            string unique = stem;
            for (int n = 2; !used.Add(unique); n++)
                unique = string.Create(CultureInfo.InvariantCulture, $"{stem}_{n}");
            names[i + 1] = string.Create(CultureInfo.InvariantCulture, $"{i + 1:D2}_{unique}.wav");
        }
        return names;
    }

    /// <summary>音源別ファイルの名前として正しいか。番号はファイルの並び順（1から）と一致すること。</summary>
    public static bool IsTrackFile(string name, int number)
    {
        const string extension = ".wav";
        string prefix = string.Create(CultureInfo.InvariantCulture, $"{number:D2}_");
        int body = prefix.Length + "mic_".Length;
        return name.Length > body + extension.Length
            && name.StartsWith(prefix, StringComparison.Ordinal)
            && name[prefix.Length..body] is "mic_" or "app_"
            && name.EndsWith(extension, StringComparison.Ordinal)
            && !name.Any(c => Forbidden.Contains(c) || char.IsControl(c));
    }

    public static string Sanitize(string displayName)
    {
        var text = new StringBuilder();
        foreach (Rune rune in displayName.EnumerateRunes())
        {
            // 壊れたサロゲートはU+FFFDとして列挙される。書式文字は見た目の順序を偽装できるため除く。
            if (rune == Rune.ReplacementChar
                || (rune.IsBmp && Forbidden.Contains((char)rune.Value))
                || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                    or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                continue;
            text.Append(rune.ToString());
        }

        string name = TrimEdges(text.ToString());
        if (name.Length > MaxNameLength)
        {
            int length = char.IsHighSurrogate(name[MaxNameLength - 1]) ? MaxNameLength - 1 : MaxNameLength;
            name = TrimEdges(name[..length]);
        }
        if (name.Length == 0)
            return Fallback;

        int dot = name.IndexOf('.');
        string stem = (dot < 0 ? name : name[..dot]).TrimEnd();
        return Reserved.Contains(stem) ? "_" + name : name;
    }

    public static string SessionFolder(DateTimeOffset startedAt, int attempt)
    {
        string name = startedAt.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        return attempt == 0 ? name : string.Create(CultureInfo.InvariantCulture, $"{name}_{attempt:D2}");
    }

    private static string TrimEdges(string value)
    {
        int start = 0, end = value.Length;
        while (start < end && IsEdge(value[start])) start++;
        while (end > start && IsEdge(value[end - 1])) end--;
        return value[start..end];
    }

    private static bool IsEdge(char c) => c == '.' || char.IsWhiteSpace(c);
}
