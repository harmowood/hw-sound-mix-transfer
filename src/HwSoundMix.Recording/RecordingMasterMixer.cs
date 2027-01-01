using HwSoundMix.Mixing;

namespace HwSoundMix.Recording;

/// <summary>
/// 録音用の全体ミックス。全音源を均等に加算し、<see cref="Mixer"/>と同じ自動音量調整をかける。
/// 1ブロック先を見て音量を決めるため保持するが、保持分は次の呼び出しか<see cref="TryDrain"/>で出すので、
/// 入れたブロック数と出したブロック数は一致し、音源別トラックとずれない。
/// </summary>
internal sealed class RecordingMasterMixer(int sources)
{
    // Mixerの定数と同じ値。一致はMasterMatchesMixerOutputで確かめる。
    private const float Limit = 0.891f;
    private const float ReleaseStep = 1.0593f;
    private const float InputClamp = 8f;

    private readonly float[] current = new float[MixFormat.BlockFrames];
    private readonly float[] held = new float[MixFormat.BlockFrames];
    private bool hasHeld;
    private float heldPeak;
    private float gain = 1f;

    public long ClippedFrames { get; private set; }

    /// <summary>1ブロック進める。1つ前のブロックを<paramref name="output"/>に出したらtrue。初回はfalse。</summary>
    public bool Push(ReadOnlySpan<float> packedSourceSamples, Span<float> output)
    {
        Array.Clear(current);
        for (int s = 0; s < sources; s++)
        {
            ReadOnlySpan<float> source = packedSourceSamples.Slice(s * MixFormat.BlockFrames, MixFormat.BlockFrames);
            for (int n = 0; n < current.Length; n++)
                current[n] += Sanitize(source[n]);
        }
        return PushCurrent(output);
    }

    public bool PushSilence(Span<float> output)
    {
        Array.Clear(current);
        return PushCurrent(output);
    }

    /// <summary>最後に保持しているブロックを出す。保持していなければfalse。</summary>
    public bool TryDrain(Span<float> output)
    {
        if (!hasHeld)
            return false;
        Emit(0f, output);
        hasHeld = false;
        return true;
    }

    private bool PushCurrent(Span<float> output)
    {
        float peak = 0f;
        foreach (float sample in current)
            peak = MathF.Max(peak, MathF.Abs(sample));

        bool emitted = hasHeld;
        if (emitted)
            Emit(peak, output);
        else
            gain = GainFor(peak); // 先頭のブロックも、最初のサンプルから上限内に収める

        current.CopyTo(held, 0);
        heldPeak = peak;
        hasHeld = true;
        return emitted;
    }

    private void Emit(float nextPeak, Span<float> output)
    {
        float from = gain;
        float to = MathF.Min(MathF.Min(GainFor(heldPeak), GainFor(nextPeak)), from * ReleaseStep);
        if (from == 1f && to == 1f)
        {
            held.CopyTo(output);
        }
        else
        {
            float delta = to - from;
            for (int n = 0; n < held.Length; n++)
            {
                float y = held[n] * (n == held.Length - 1 ? to : from + delta * (n + 1) / held.Length);
                if (MathF.Abs(y) > 1f)
                    ClippedFrames++;
                output[n] = Math.Clamp(y, -Limit, Limit);
            }
        }
        gain = to;
    }

    private static float GainFor(float peak) => peak == 0f ? 1f : MathF.Min(1f, Limit / peak);

    private static float Sanitize(float value) =>
        float.IsFinite(value) ? Math.Clamp(value, -InputClamp, InputClamp) : 0f;
}
