using HwSoundMix.Mixing;

namespace HwSoundMix.Engine;

public readonly record struct SourceId(int Slot, int Generation);
public readonly record struct OutputId(int Slot, int Generation);

public enum EngineState { Stopped, Running, Failed }

public readonly record struct EngineStatus(
    EngineState State,
    int ErrorCode,
    long Blocks,
    long SkippedBlocks,
    double LastDelayMs,
    double MaxDelayMs);

public sealed class OutputStartFlag
{
    private const int Pending = 0;
    private const int Signaled = 1;
    private const int Adopting = 2;
    private const int Adopted = 3;
    private const int Expired = 4;

    private int state;
    private int bound;

    public bool IsSignaled => Volatile.Read(ref state) == Signaled;
    public bool IsAdopted => Volatile.Read(ref state) == Adopted;
    public bool IsExpired => Volatile.Read(ref state) == Expired;

    public bool Signal() => Interlocked.CompareExchange(ref state, Signaled, Pending) == Pending;

    internal bool TryBind() => Interlocked.CompareExchange(ref bound, 1, 0) == 0;

    internal bool TryBeginAdopt() => Interlocked.CompareExchange(ref state, Adopting, Signaled) == Signaled;

    internal bool TryCommitAdopt() => Interlocked.CompareExchange(ref state, Adopted, Adopting) == Adopting;

    internal void Expire() => Interlocked.Exchange(ref state, Expired);
}

internal interface IMixEngineOutputObserver
{
    void OnOutputAdded(MixEngine engine, AudioQueue queue, OutputId outputId);
    void OnRemoveOutputEntered(MixEngine engine, OutputId outputId);
    void OnOutputRemoved(MixEngine engine, OutputId outputId);
}
