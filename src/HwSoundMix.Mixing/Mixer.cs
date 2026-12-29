namespace HwSoundMix.Mixing;

public readonly record struct OutputStats(float Reduction, long ClippedFrames);

public sealed class Mixer
{
    private const float Limit = 0.891f;
    private const float ReleaseStep = 1.0593f;
    private const float InputClamp = 8f;

    private readonly int sources;
    private readonly int outputs;
    private MixSettings settings;
    private readonly float[] lastGain;
    private readonly float[] held;
    private readonly float[] current = new float[MixFormat.BlockFrames];
    private readonly float[] prevPeak;
    private readonly float[] prevB;
    private readonly long[] clippedFrames;

    public Mixer(int sources, int outputs)
    {
        settings = new MixSettings(sources, outputs);
        this.sources = sources;
        this.outputs = outputs;
        lastGain = new float[sources * outputs];
        held = new float[outputs * MixFormat.BlockFrames];
        prevPeak = new float[outputs];
        prevB = new float[outputs];
        clippedFrames = new long[outputs];
        Array.Fill(prevB, 1f);
    }

    public void Apply(MixSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.Sources != sources || settings.Outputs != outputs)
            throw new ArgumentException("Settings dimensions must match the mixer.", nameof(settings));

        Volatile.Write(ref this.settings, settings);
    }

    public void Process(ReadOnlySpan<float> inputs, Span<float> outputs) =>
        Process(inputs, outputs, ReadOnlySpan<bool>.Empty, ReadOnlySpan<int>.Empty);

    public void Process(
        ReadOnlySpan<float> inputs,
        Span<float> outputs,
        ReadOnlySpan<bool> activeOutputs,
        ReadOnlySpan<int> sourceSkipFrames)
    {
        if (inputs.Length != sources * MixFormat.BlockFrames)
            throw new ArgumentException("Input span length must equal sources * BlockFrames.", nameof(inputs));
        if (outputs.Length != this.outputs * MixFormat.BlockFrames)
            throw new ArgumentException("Output span length must equal outputs * BlockFrames.", nameof(outputs));
        if (!activeOutputs.IsEmpty && activeOutputs.Length != this.outputs)
            throw new ArgumentException("Active output mask length must equal outputs.", nameof(activeOutputs));
        if (!sourceSkipFrames.IsEmpty && sourceSkipFrames.Length != sources * this.outputs)
            throw new ArgumentException("Source skip frame table length must equal sources * outputs.", nameof(sourceSkipFrames));

        MixSettings currentSettings = Volatile.Read(ref settings);
        bool autoReduce = currentSettings.AutoReduce;

        for (int o = 0; o < this.outputs; o++)
        {
            Span<float> dst = outputs.Slice(o * MixFormat.BlockFrames, MixFormat.BlockFrames);
            if (!activeOutputs.IsEmpty && !activeOutputs[o])
            {
                dst.Clear();
                continue;
            }

            Array.Clear(current);
            for (int s = 0; s < sources; s++)
            {
                Route route = currentSettings.GetRouteUnchecked(s, o);
                float to = route.Enabled && !route.Muted ? route.Gain : 0f;
                int index = s * this.outputs + o;
                float from = lastGain[index];
                if (from == 0f && to == 0f)
                    continue;

                int skip = sourceSkipFrames.IsEmpty
                    ? 0
                    : Math.Clamp(sourceSkipFrames[index], 0, MixFormat.BlockFrames);

                if (skip < MixFormat.BlockFrames)
                {
                    ReadOnlySpan<float> src = inputs.Slice(s * MixFormat.BlockFrames, MixFormat.BlockFrames);
                    if (from == to)
                    {
                        for (int n = skip; n < MixFormat.BlockFrames; n++)
                            current[n] += Sanitize(src[n]) * to;
                    }
                    else
                    {
                        float delta = to - from;
                        for (int n = skip; n < MixFormat.BlockFrames - 1; n++)
                        {
                            float gain = from + delta * (n + 1) / MixFormat.BlockFrames;
                            current[n] += Sanitize(src[n]) * gain;
                        }

                        current[MixFormat.BlockFrames - 1] += Sanitize(src[MixFormat.BlockFrames - 1]) * to;
                    }
                }

                lastGain[index] = to;
            }

            float peak = 0f;
            for (int n = 0; n < MixFormat.BlockFrames; n++)
            {
                float abs = MathF.Abs(current[n]);
                if (abs > peak)
                    peak = abs;
            }

            float pPrev = prevPeak[o];
            float bPrev = prevB[o];
            float rPrev = !autoReduce || pPrev == 0f ? 1f : MathF.Min(1f, Limit / pPrev);
            float r = !autoReduce || peak == 0f ? 1f : MathF.Min(1f, Limit / peak);
            float b = MathF.Min(MathF.Min(rPrev, r), bPrev * ReleaseStep);

            Span<float> heldBlock = held.AsSpan(o * MixFormat.BlockFrames, MixFormat.BlockFrames);
            long clipped = 0;

            if (autoReduce && bPrev == 1f && b == 1f)
            {
                heldBlock.CopyTo(dst);
            }
            else
            {
                float clampLimit = autoReduce ? Limit : 1f;
                bool unitGain = bPrev == 1f && b == 1f;
                float bDelta = b - bPrev;

                for (int n = 0; n < MixFormat.BlockFrames; n++)
                {
                    float y = unitGain
                        ? heldBlock[n]
                        : heldBlock[n] * (n == MixFormat.BlockFrames - 1
                            ? b
                            : bPrev + bDelta * (n + 1) / MixFormat.BlockFrames);
                    if (MathF.Abs(y) > 1f)
                        clipped++;
                    dst[n] = Math.Clamp(y, -clampLimit, clampLimit);
                }
            }

            current.CopyTo(heldBlock);
            prevPeak[o] = peak;
            Volatile.Write(ref prevB[o], b);
            if (clipped != 0)
                Interlocked.Add(ref clippedFrames[o], clipped);
        }
    }

    public void Reset()
    {
        Array.Clear(lastGain);
        Array.Clear(held);
        Array.Clear(prevPeak);
        for (int o = 0; o < outputs; o++)
        {
            Volatile.Write(ref prevB[o], 1f);
            Interlocked.Exchange(ref clippedFrames[o], 0);
        }
    }

    public void ResetSource(int source)
    {
        if ((uint)source >= (uint)sources)
            throw new ArgumentOutOfRangeException(nameof(source));

        Array.Clear(lastGain, source * outputs, outputs);
    }

    public void ResetOutput(int output)
    {
        if ((uint)output >= (uint)outputs)
            throw new ArgumentOutOfRangeException(nameof(output));

        for (int s = 0; s < sources; s++)
            lastGain[s * outputs + output] = 0f;

        Array.Clear(held, output * MixFormat.BlockFrames, MixFormat.BlockFrames);
        prevPeak[output] = 0f;
        Volatile.Write(ref prevB[output], 1f);
        Interlocked.Exchange(ref clippedFrames[output], 0);
    }

    public OutputStats GetStats(int output)
    {
        if ((uint)output >= (uint)outputs)
            throw new ArgumentOutOfRangeException(nameof(output));

        return new OutputStats(Volatile.Read(ref prevB[output]), Interlocked.Read(ref clippedFrames[output]));
    }

    private static float Sanitize(float value) =>
        float.IsFinite(value) ? Math.Clamp(value, -InputClamp, InputClamp) : 0f;
}
