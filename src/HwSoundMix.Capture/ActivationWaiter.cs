namespace HwSoundMix.Capture;

internal enum ActivationWaitStatus
{
    Completed,
    Stopped,
    TimedOut
}

internal sealed class ActivationWaiter<TResource>
{
    private readonly Lock gate = new();
    private readonly Action<TResource> release;
    private readonly ManualResetEvent completedEvent = new(false);

    private bool completed;
    private bool abandoned;
    private bool hasResource;
    private int hresult;
    private TResource? resource;

    public ActivationWaiter(Action<TResource> release)
    {
        this.release = release;
    }

    public void Complete(int hr, TResource? value, bool hasValue)
    {
        bool releaseNow = false;

        lock (gate)
        {
            if (completed || abandoned)
            {
                releaseNow = hasValue;
            }
            else
            {
                completed = true;
                hresult = hr;
                resource = value;
                hasResource = hasValue;
                completedEvent.Set();
            }
        }

        if (releaseNow)
            release(value!);
    }

    public ActivationWaitStatus Wait(
        WaitHandle stopSignal,
        TimeSpan timeout,
        out int hr,
        out TResource? value,
        out bool hasValue)
    {
        int signaled = WaitHandle.WaitAny([stopSignal, completedEvent], timeout);

        bool releaseTaken = false;
        TResource? taken = default;
        ActivationWaitStatus status;
        hr = 0;
        value = default;
        hasValue = false;

        lock (gate)
        {
            abandoned = true;

            if (signaled == 1 && completed)
            {
                hr = hresult;
                value = resource;
                hasValue = hasResource;
                resource = default;
                hasResource = false;
                status = ActivationWaitStatus.Completed;
            }
            else
            {
                if (hasResource)
                {
                    taken = resource;
                    resource = default;
                    hasResource = false;
                    releaseTaken = true;
                }

                status = signaled == 0
                    ? ActivationWaitStatus.Stopped
                    : ActivationWaitStatus.TimedOut;
            }
        }

        completedEvent.Dispose();

        if (releaseTaken)
            release(taken!);

        return status;
    }

    public void Abandon()
    {
        bool releaseTaken = false;
        TResource? taken = default;

        lock (gate)
        {
            if (abandoned)
                return;

            abandoned = true;
            if (hasResource)
            {
                taken = resource;
                resource = default;
                hasResource = false;
                releaseTaken = true;
            }
        }

        completedEvent.Dispose();

        if (releaseTaken)
            release(taken!);
    }
}
