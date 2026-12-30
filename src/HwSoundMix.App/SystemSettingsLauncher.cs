using System.ComponentModel;
using System.Diagnostics;

namespace HwSoundMix.App;

internal readonly record struct SystemSettingsLaunchResult(bool Succeeded, string? ErrorKind = null)
{
    public static SystemSettingsLaunchResult Success { get; } = new(true);
    public static SystemSettingsLaunchResult Failure(string errorKind) => new(false, errorKind);
}

internal interface ISystemSettingsLauncher
{
    SystemSettingsLaunchResult OpenVolumeMixer();
}

internal sealed class WindowsSystemSettingsLauncher : ISystemSettingsLauncher
{
    public const string VolumeMixerUri = "ms-settings:apps-volume";

    private readonly Func<ProcessStartInfo, Process?> processStarter;

    public static WindowsSystemSettingsLauncher Instance { get; } = new();

    public WindowsSystemSettingsLauncher()
        : this(Process.Start)
    {
    }

    internal WindowsSystemSettingsLauncher(Func<ProcessStartInfo, Process?> processStarter)
    {
        this.processStarter = processStarter ?? throw new ArgumentNullException(nameof(processStarter));
    }

    public SystemSettingsLaunchResult OpenVolumeMixer() => LaunchAllowedUri(VolumeMixerUri);

    internal SystemSettingsLaunchResult LaunchAllowedUri(string? uri)
    {
        if (!IsAllowedSettingsUri(uri))
            return SystemSettingsLaunchResult.Failure("DisallowedUri");

        try
        {
            var startInfo = new ProcessStartInfo(VolumeMixerUri)
            {
                UseShellExecute = true
            };
            using Process? process = processStarter(startInfo);
            return SystemSettingsLaunchResult.Success;
        }
        catch (Win32Exception)
        {
            return SystemSettingsLaunchResult.Failure("Win32Exception");
        }
        catch (InvalidOperationException)
        {
            return SystemSettingsLaunchResult.Failure("InvalidOperationException");
        }
        catch (PlatformNotSupportedException)
        {
            return SystemSettingsLaunchResult.Failure("PlatformNotSupportedException");
        }
        catch (NotSupportedException)
        {
            return SystemSettingsLaunchResult.Failure("NotSupportedException");
        }
    }

    internal static bool IsAllowedSettingsUri(string? uri) =>
        string.Equals(uri, VolumeMixerUri, StringComparison.Ordinal);
}
