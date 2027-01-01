using System.Runtime.InteropServices;
using System.Windows.Interop;
using HwSoundMix.App.Core;

namespace HwSoundMix.App;

internal interface IPowerNotificationRegistrar
{
    nint Register(nint hwnd, out int errorCode);
    bool Unregister(nint registrationHandle);
}

internal sealed class WindowsPowerNotificationRegistrar : IPowerNotificationRegistrar
{
    private const uint DeviceNotifyWindowHandle = 0;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint RegisterSuspendResumeNotification(nint hRecipient, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterSuspendResumeNotification(nint registrationHandle);

    public nint Register(nint hwnd, out int errorCode)
    {
        nint handle = RegisterSuspendResumeNotification(hwnd, DeviceNotifyWindowHandle);
        errorCode = handle == nint.Zero ? Marshal.GetLastWin32Error() : 0;
        return handle;
    }

    public bool Unregister(nint registrationHandle) =>
        UnregisterSuspendResumeNotification(registrationHandle);
}

internal sealed class PowerNotificationBridge : IDisposable
{
    internal const int WmPowerBroadcast = 0x0218;
    internal const int PbtApmSuspend = 0x0004;
    internal const int PbtApmResumeSuspend = 0x0007;
    internal const int PbtApmResumeAutomatic = 0x0012;

    private readonly AppController controller;
    private readonly IPowerNotificationRegistrar registrar;
    private nint hwnd;
    private HwndSource? hwndSource;
    private nint registrationHandle;
    private bool hookAttached;
    private bool disposed;

    public PowerNotificationBridge(AppController controller, IPowerNotificationRegistrar registrar)
    {
        this.controller = controller ?? throw new ArgumentNullException(nameof(controller));
        this.registrar = registrar ?? throw new ArgumentNullException(nameof(registrar));
    }

    public bool IsRegistered => registrationHandle != nint.Zero;
    public bool IsHookAttached => hookAttached;

    /// <summary>破棄はアプリの終了開始を兼ねる。どの終了の経路でも、音を止める前に破棄する。</summary>
    public bool IsShuttingDown => disposed;

    public bool Attach(nint windowHandle, HwndSource? source)
    {
        if (disposed || windowHandle == nint.Zero)
            return false;

        hwnd = windowHandle;
        hwndSource = source;
        return TryRegister();
    }

    public bool RetryRegister() => TryRegister();

    private bool TryRegister()
    {
        if (disposed || hwnd == nint.Zero)
            return false;
        if (registrationHandle != nint.Zero)
            return true;

        if (hwndSource is not null && !hookAttached)
        {
            hwndSource.AddHook(WndProcHook);
            hookAttached = true;
        }

        nint handle = registrar.Register(hwnd, out int errorCode);
        if (handle == nint.Zero)
        {
            if (hookAttached && hwndSource is not null)
            {
                hwndSource.RemoveHook(WndProcHook);
                hookAttached = false;
            }
            controller.SetPowerNotificationRegistrationFailed(
                $"スリープ・復帰の通知を登録できませんでした（エラーコード: {errorCode}）。再登録するまで開始できません。");
            return false;
        }

        registrationHandle = handle;
        controller.SetPowerNotificationRegistered();
        return true;
    }

    internal bool HandleWindowMessage(int msg, nint wParam)
    {
        if (disposed || msg != WmPowerBroadcast)
            return false;

        switch ((int)wParam)
        {
            case PbtApmSuspend:
                controller.OnPowerSuspend();
                return true;
            case PbtApmResumeAutomatic:
                controller.OnPowerResume(PowerResumeKind.Automatic);
                return true;
            case PbtApmResumeSuspend:
                controller.OnPowerResume(PowerResumeKind.Suspend);
                return true;
            default:
                return false;
        }
    }

    private nint WndProcHook(nint sourceHwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        HandleWindowMessage(msg, wParam);
        return nint.Zero;
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        controller.BeginShutdown();

        if (hookAttached && hwndSource is not null)
        {
            hwndSource.RemoveHook(WndProcHook);
            hookAttached = false;
        }

        nint handle = registrationHandle;
        registrationHandle = nint.Zero;
        if (handle != nint.Zero)
        {
            try { registrar.Unregister(handle); } catch { }
        }
    }
}
