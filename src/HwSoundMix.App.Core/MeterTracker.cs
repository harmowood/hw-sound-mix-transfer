using HwSoundMix.Mixing;

namespace HwSoundMix.App.Core;

internal sealed class MeterTracker
{
    public const float MinDb = -60f;
    public const float DecayDbPerSecond = 20f;

    private readonly Queue<(long TimestampTicks, float Peak)> recentPeaks = new();

    private float barDb = MinDb;
    private long lastBarTicks;
    private bool hasBarSample;

    private bool hasDisplayedDb;
    private long lastDbUpdateTicks;
    private string displayDb = string.Empty;

    private long lastClippedFrames;
    private long lastClipTicks;
    private bool hasClipped;
    private bool isAutoReducing;
    private bool isClipping;

    public MeterSnapshot Snapshot => new(barDb, displayDb, isAutoReducing, isClipping);

    public void Reset()
    {
        recentPeaks.Clear();
        barDb = MinDb;
        lastBarTicks = 0;
        hasBarSample = false;
        hasDisplayedDb = false;
        lastDbUpdateTicks = 0;
        displayDb = string.Empty;
        lastClippedFrames = 0;
        lastClipTicks = 0;
        hasClipped = false;
        isAutoReducing = false;
        isClipping = false;
    }

    public void UpdateSource(float peak, long nowTicks, long clockFrequency)
    {
        UpdateBarAndDb(peak, nowTicks, clockFrequency);
        isAutoReducing = false;
        isClipping = false;
    }

    public void UpdateOutput(float peak, OutputStats stats, bool autoReduce, long nowTicks, long clockFrequency)
    {
        UpdateBarAndDb(peak, nowTicks, clockFrequency);
        isAutoReducing = autoReduce && stats.Reduction < 1f;

        if (stats.ClippedFrames < lastClippedFrames)
        {
            lastClippedFrames = stats.ClippedFrames;
        }
        else if (stats.ClippedFrames > lastClippedFrames)
        {
            lastClippedFrames = stats.ClippedFrames;
            if (!autoReduce)
            {
                hasClipped = true;
                lastClipTicks = nowTicks;
            }
        }

        if (autoReduce)
        {
            hasClipped = false;
            isClipping = false;
        }
        else
        {
            long clipWindowTicks = checked(clockFrequency * 2);
            isClipping = hasClipped && nowTicks >= lastClipTicks && (nowTicks - lastClipTicks) < clipWindowTicks;
            if (!isClipping)
                hasClipped = false;
        }
    }

    private void UpdateBarAndDb(float peak, long nowTicks, long clockFrequency)
    {
        float sanitized = float.IsFinite(peak) && peak > 0f ? peak : 0f;
        float instantDb = sanitized <= 0f ? MinDb : Math.Clamp(20f * MathF.Log10(sanitized), MinDb, 0f);

        if (!hasBarSample)
        {
            barDb = instantDb;
            hasBarSample = true;
        }
        else
        {
            long deltaTicks = nowTicks > lastBarTicks ? nowTicks - lastBarTicks : 0;
            float dtSeconds = clockFrequency > 0 ? (float)((double)deltaTicks / clockFrequency) : 0f;
            float decayed = MathF.Max(MinDb, barDb - DecayDbPerSecond * dtSeconds);
            barDb = instantDb >= decayed ? instantDb : decayed;
        }

        lastBarTicks = nowTicks;

        // 1-second sliding peak window evaluated strictly by monotonic clock timestamps.
        if (recentPeaks.Count > 0 && nowTicks < recentPeaks.Peek().TimestampTicks)
            recentPeaks.Clear();

        recentPeaks.Enqueue((nowTicks, sanitized));
        while (recentPeaks.Count > 0 && (nowTicks - recentPeaks.Peek().TimestampTicks) > clockFrequency)
            recentPeaks.Dequeue();

        long halfSecondTicks = clockFrequency / 2;
        if (!hasDisplayedDb || (nowTicks - lastDbUpdateTicks) >= halfSecondTicks)
        {
            float maxPeak = 0f;
            foreach ((_, float p) in recentPeaks)
            {
                if (p > maxPeak)
                    maxPeak = p;
            }

            displayDb = FormatDisplayDb(maxPeak);
            hasDisplayedDb = true;
            lastDbUpdateTicks = nowTicks;
        }
    }

    public static string FormatDisplayDb(float peak)
    {
        if (!float.IsFinite(peak) || peak <= 0f)
            return "無音";

        double db = 20.0 * Math.Log10(peak);
        if (db < -60.0)
            return "無音";
        if (db >= 0.0)
            return "0 dB";

        int rounded = (int)Math.Round(db, MidpointRounding.AwayFromZero);
        if (rounded >= 0)
            return "0 dB";

        return $"−{-rounded} dB";
    }
}
