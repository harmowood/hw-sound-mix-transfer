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
