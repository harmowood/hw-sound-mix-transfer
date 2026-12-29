namespace HwSoundMix.App.Core;

public interface ITransferPermit
{
    bool TryBegin();
    void End();
}

internal interface ILiveTransferPermit : ITransferPermit
{
    bool IsRevoked();
    bool IsEnabled();
}

public enum StopOutcome { Unconfirmed, Succeeded, Failed }

public readonly record struct StopResult(StopOutcome Outcome, int? ErrorCode)
{
    public static StopResult Success => new(StopOutcome.Succeeded, null);
    internal static StopResult Timeout => new(StopOutcome.Unconfirmed, unchecked((int)0x800705B4));
    internal static StopResult Failure(Exception ex) => new(StopOutcome.Failed, ex.HResult);
}

internal interface IRecordingHandle : IDisposable
{
    void Start(ITransferPermit permit);
    StopResult Stop();
}

public enum PowerResumeKind { Automatic, Suspend }

// One short critical section across the entire tree. No callbacks or I/O under the lock.
internal sealed class TransferPermit : ILiveTransferPermit
{
    private readonly object gate;
    private readonly TransferPermit? parent;
    private readonly TransferPermit root;
    private readonly Func<bool>? gapExceeded;
    private readonly Action? onGapDetected;
    private bool active, revoked;
    private int inFlight;

    public TransferPermit(TransferPermit? parent = null, Func<bool>? gapExceeded = null, Action? onGapDetected = null)
    {
        this.parent = parent;
        root = parent?.root ?? this;
        gate = parent?.gate ?? new object();
        this.gapExceeded = gapExceeded;
        this.onGapDetected = onGapDetected;
    }

    private bool Revoked => revoked || (parent is not null && parent.Revoked);
    private bool Enabled => active && !revoked && (parent is null || parent.Enabled);
    public int InFlight { get { lock (gate) return inFlight; } }

    public bool IsRevoked()
    {
        lock (gate) return Revoked;
    }

    public bool IsEnabled()
    {
        lock (gate) return Enabled;
    }

    public bool TryActivate()
    {
        lock (gate)
        {
            if (revoked || parent is { Enabled: false }) return false;
            return active = true;
        }
    }

    public void Revoke()
    {
        lock (gate) revoked = true;
    }

    public bool TryBegin()
    {
        bool notifyGap = false;
        bool admitted = false;
        lock (gate)
        {
            if (Enabled)
            {
                if (root.gapExceeded is { } check && check())
                {
                    root.revoked = true;
                    notifyGap = true;
                }
                else
                {
                    for (var p = this; p != null; p = p.parent) p.inFlight++;
                    admitted = true;
                }
            }
        }
        if (notifyGap) root.onGapDetected?.Invoke();
        return admitted;
    }

    public void WaitForTransfers()
    {
        lock (gate)
            while (inFlight != 0) Monitor.Wait(gate);
    }

    public void End()
    {
        lock (gate)
        {
            if (inFlight == 0) throw new InvalidOperationException("No transfer is in progress.");
            for (var p = this; p != null; p = p.parent) p.inFlight--;
            if (revoked && inFlight == 0) Monitor.PulseAll(gate);
        }
    }
}
