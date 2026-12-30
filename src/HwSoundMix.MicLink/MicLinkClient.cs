using Microsoft.Win32.SafeHandles;
using System.ComponentModel;

namespace HwSoundMix.MicLink;

public enum MicLinkErrorKind
{
    None,
    VersionMismatch,
    InvalidResponse,
    InUse,
    AccessDenied,
    UnsupportedFormat,
    NoDevice,
    DeviceRemoved,
    IoError
}

public enum MicLinkOperation
{
    None,
    Open,
    Connect,
    Status,
    Write,
    Close
}

public readonly record struct MicLinkError(
    MicLinkErrorKind Kind,
    MicLinkOperation Operation,
    int NativeErrorCode)
{
    public static MicLinkError None => default;

    public bool IsLost => Kind is MicLinkErrorKind.NoDevice or MicLinkErrorKind.DeviceRemoved;

    public int HResult
    {
        get
        {
            if (NativeErrorCode > 0)
                return unchecked((int)(0x80070000u | ((uint)NativeErrorCode & 0xFFFFu)));

            return Kind switch
            {
                MicLinkErrorKind.None => 0,
                MicLinkErrorKind.VersionMismatch => unchecked((int)0x8007051A),
                MicLinkErrorKind.InvalidResponse => unchecked((int)0x8007000D),
                MicLinkErrorKind.InUse => unchecked((int)0x80070020),
                MicLinkErrorKind.AccessDenied => unchecked((int)0x80070005),
                MicLinkErrorKind.UnsupportedFormat => unchecked((int)0x80070032),
                MicLinkErrorKind.NoDevice => unchecked((int)0x80070002),
                MicLinkErrorKind.DeviceRemoved => unchecked((int)0x80070651),
                _ => unchecked((int)0x80004005)
            };
        }
    }

    public string GetUserMessage() => Kind switch
    {
        MicLinkErrorKind.None => string.Empty,
        MicLinkErrorKind.VersionMismatch => "仮想マイクのバージョンが対応していません",
        MicLinkErrorKind.InvalidResponse => "仮想マイクの応答が正しくありません",
        MicLinkErrorKind.InUse => "仮想マイクは他のアプリが使用中です",
        MicLinkErrorKind.AccessDenied => "仮想マイクへのアクセスが拒否されました",
        MicLinkErrorKind.UnsupportedFormat => "仮想マイクの形式が対応していません",
        MicLinkErrorKind.NoDevice => "仮想マイクが見つかりません",
        MicLinkErrorKind.DeviceRemoved => "仮想マイクが取り外されました",
        _ => "仮想マイクとの通信に失敗しました"
    };

    public string FormatDetail() => Kind == MicLinkErrorKind.None
        ? string.Empty
        : $"{Operation} failed ({Kind}, error={NativeErrorCode})";

    public static MicLinkError FromWin32(MicLinkOperation operation, int nativeErrorCode)
    {
        MicLinkErrorKind kind = nativeErrorCode switch
        {
            1306 => MicLinkErrorKind.VersionMismatch,
            50 => MicLinkErrorKind.UnsupportedFormat,
            32 => MicLinkErrorKind.InUse,
            5 => MicLinkErrorKind.AccessDenied,
            2 => MicLinkErrorKind.NoDevice,
            1617 => MicLinkErrorKind.DeviceRemoved,
            _ => MicLinkErrorKind.IoError
        };
        return new MicLinkError(kind, operation, nativeErrorCode);
    }
}

public sealed class MicLinkException : Exception
{
    public MicLinkError Error { get; }
    public MicLinkErrorKind Kind => Error.Kind;
    public MicLinkOperation Operation => Error.Operation;
    public int NativeErrorCode => Error.NativeErrorCode;
    public string UserMessage => Error.GetUserMessage();
    public string Detail => Error.FormatDetail();
    public override string Message => Error.FormatDetail();

    // Keep construction allocation-free of string formatting on audio threads; format lazily outside audio processing.
    public MicLinkException(MicLinkError error, Exception? innerException = null)
        : base(null, innerException)
    {
        Error = error;
        HResult = error.HResult;
    }
}

internal struct MicStatusTracker
{
    private ulong totalAccepted;
    private ulong previousConsumed;
    private ulong previousSilence;
    private ulong previousOverrun;

    public readonly ulong TotalAccepted => totalAccepted;
    public readonly ulong Consumed => previousConsumed;
    public readonly ulong Silence => previousSilence;
    public readonly ulong Overrun => previousOverrun;

    public void Reset(MicStatus connectStatus)
    {
        totalAccepted = 0;
        previousConsumed = connectStatus.Consumed;
        previousSilence = connectStatus.Silence;
        previousOverrun = connectStatus.Overrun;
    }

    internal void SetStateForTest(ulong accepted, ulong consumed, ulong silence, ulong overrun)
    {
        totalAccepted = accepted;
        previousConsumed = consumed;
        previousSilence = silence;
        previousOverrun = overrun;
    }

    public bool Validate(MicStatus status, MicLinkOperation operation)
    {
        if (status.Accepted < 0)
            throw new MicLinkException(new MicLinkError(MicLinkErrorKind.InvalidResponse, operation, 0));

        ulong accepted = (ulong)status.Accepted;
        if (accepted > ulong.MaxValue - totalAccepted)
            throw new MicLinkException(new MicLinkError(MicLinkErrorKind.InvalidResponse, operation, 0));

        ulong nextTotalAccepted = totalAccepted + accepted;
        if (status.Consumed < previousConsumed ||
            status.Consumed > nextTotalAccepted ||
            status.Silence < previousSilence ||
            status.Overrun < previousOverrun)
        {
            throw new MicLinkException(new MicLinkError(MicLinkErrorKind.InvalidResponse, operation, 0));
        }

        bool advanced = status.Consumed > previousConsumed;
        totalAccepted = nextTotalAccepted;
        previousConsumed = status.Consumed;
        previousSilence = status.Silence;
        previousOverrun = status.Overrun;
        return advanced;
    }
}

public interface IMicLinkClient : IDisposable
{
    MicLinkError LastError { get; }
    MicStatus Connect();
    bool TryConnect(Func<bool>? shouldContinue, out MicStatus status);
    MicStatus Status();
    MicStatus Write(uint generation, ReadOnlySpan<short> samples);
}

public sealed class MicLinkClient : IMicLinkClient
{
    public const int MaxWriteFrames = MicProtocol.MaxFrames;
    public const int DriverCapacityFrames = MicProtocol.CapacityFrames;

    private readonly Func<IMicDevice> openDevice;
    private IMicDevice? device;
    private MicProtocol? protocol;
    private MicStatusTracker tracker;
    private bool connected;
    private bool faulted;
    private bool disposed;

    internal Func<string, SafeFileHandle>? OpenFile { private get; init; }

    public MicLinkClient(MicPort port)
    {
        _ = MicDevice.DevicePath(port);
        openDevice = () => new MicDevice(port, OpenFile);
    }

    public MicLinkClient(MicPort port, IMicDevice device)
        : this(port, () => device ?? throw new ArgumentNullException(nameof(device)))
    {
    }

    public MicLinkClient(MicPort port, Func<IMicDevice> openDevice)
    {
        _ = MicDevice.DevicePath(port);
        this.openDevice = openDevice ?? throw new ArgumentNullException(nameof(openDevice));
    }

    public MicLinkError LastError { get; private set; }

    public MicStatus Connect()
    {
        TryConnect(shouldContinue: null, out MicStatus status);
        return status;
    }

    public bool TryConnect(Func<bool>? shouldContinue, out MicStatus status)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (connected || faulted)
            throw new InvalidOperationException("MicLinkClient has already been connected or faulted.");

        status = default;
        if (shouldContinue is not null && !shouldContinue())
            return false;

        IMicDevice opened;
        try
        {
            opened = openDevice();
        }
        catch (Win32Exception ex)
        {
            throw Fail(MicLinkError.FromWin32(MicLinkOperation.Open, ex.NativeErrorCode), ex);
        }

        device = opened;

        if (shouldContinue is not null && !shouldContinue())
        {
            CloseDevice();
            return false;
        }

        var micProtocol = new MicProtocol(opened);
        try
        {
            status = micProtocol.Connect();
        }
        catch (Win32Exception ex)
        {
            CloseDevice();
            throw Fail(MicLinkError.FromWin32(MicLinkOperation.Connect, ex.NativeErrorCode), ex);
        }
        catch (MicLinkException ex)
        {
            CloseDevice();
            throw Fail(ex.Error, ex);
        }
        catch
        {
            CloseDevice();
            faulted = true;
            throw;
        }

        tracker.Reset(status);
        protocol = micProtocol;
        connected = true;
        return true;
    }

    public MicStatus Status()
    {
        EnsureReady();

        try
        {
            MicStatus status = protocol!.Status();
            tracker.Validate(status, MicLinkOperation.Status);
            return status;
        }
        catch (Win32Exception ex)
        {
            throw Fail(MicLinkError.FromWin32(MicLinkOperation.Status, ex.NativeErrorCode), ex);
        }
        catch (MicLinkException ex)
        {
            throw Fail(ex.Error, ex);
        }
        catch
        {
            faulted = true;
            throw;
        }
    }

    public MicStatus Write(uint generation, ReadOnlySpan<short> samples)
    {
        EnsureReady();

        try
        {
            MicStatus status = protocol!.Write(generation, samples);
            tracker.Validate(status, MicLinkOperation.Write);
            return status;
        }
        catch (ArgumentOutOfRangeException)
        {
            throw;
        }
        catch (Win32Exception ex)
        {
            throw Fail(MicLinkError.FromWin32(MicLinkOperation.Write, ex.NativeErrorCode), ex);
        }
        catch (MicLinkException ex)
        {
            throw Fail(ex.Error, ex);
        }
        catch
        {
            faulted = true;
            throw;
        }
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        connected = false;
        protocol = null;
        CloseDevice();
    }

    internal void SetTrackerStateForTest(ulong accepted, ulong consumed, ulong silence, ulong overrun)
    {
        tracker.SetStateForTest(accepted, consumed, silence, overrun);
    }

    private void EnsureReady()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (faulted)
            throw new MicLinkException(LastError);
        if (!connected || protocol is null)
            throw new InvalidOperationException("MicLinkClient is not connected.");
    }

    private MicLinkException Fail(MicLinkError error, Exception? inner)
    {
        faulted = true;
        LastError = error;
        return inner is MicLinkException mle && mle.Error == error
            ? mle
            : new MicLinkException(error, inner);
    }

    private void CloseDevice()
    {
        IMicDevice? toDispose = device;
        device = null;
        toDispose?.Dispose();
    }
}
