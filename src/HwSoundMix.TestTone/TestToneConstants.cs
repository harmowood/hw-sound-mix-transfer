namespace HwSoundMix.TestTone;

public static class TestToneConstants
{
    public const int DefaultSampleRate = 48_000;
    public const double FirstFrequencyHz = 440.0;
    public const double SecondFrequencyHz = 880.0;
    public const double Amplitude = 0.1;
    public const int ToneSamples = 48_000;
    public const int SilenceSamples = 48_000;
    public const int FadeSamples = 480;
    public const int TotalSamples = ToneSamples + SilenceSamples + ToneSamples;
    public const int MaxDurationSeconds = 120;

    public const double NoiseFloorDbfs = -120.0;
    public const double MinSignalLevelDbfs = -55.0;
    public const double MaxQuietRelativeDb = -50.0;
    public const int ExpectedToneLengthMs = 992;
    public const int ToneLengthToleranceMs = 5;
    public const int ExpectedGapLengthMs = 1_008;
    public const int GapLengthToleranceMs = 5;
    public const int ExclusionMarginMs = 20;
    public const double FrequencyToleranceHz = 1.0;
    public const double MinSearchFrequencyHz = 200.0;
    public const double MaxSearchFrequencyHz = 2_000.0;
    public const double MaxResidualDb = -40.0;
}
