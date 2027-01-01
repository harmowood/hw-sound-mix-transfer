namespace HwSoundMix.TestTone;

public sealed record ObservedLoss(int CompressedFrames, int SilencedFrames)
{
    public int ObservedFrames => CompressedFrames + SilencedFrames;
    public bool SilenceReplacementInQuietObservable => false;
}

// hwmicsend の既知の位相・フェードを利用する。切り詰めは参照側だけを進め、
// 無音置換は両側を進める。時間を逆向きに補正すると重複まで許すため禁止。
internal static class RepeatAnalyzer
{
    private const int BudgetMs = 30;
    private const double SampleTolerance = 0.01;

    public static ChannelAnalysis Analyze(ReadOnlySpan<float> samples, int rate, double minTail,
        List<ToneSegment> tones, double level, double? quiet)
    {
        List<string> codes = [];
        double tail = Math.Max(0, (double)samples.Length / rate - (tones[^1].StartMs + tones[^1].LengthMs) / 1000.0);
        if (tail < minTail) codes.Add("TAIL");
        double amplitude = 0;
        foreach (float sample in samples)
            amplitude = Math.Max(amplitude, Math.Abs(sample));

        float[] reference = ReferencePeriod(rate);
        int start = FindStart(samples, reference, rate, amplitude, tones[0].StartMs);
        int length = (tones.Count * 2 - 1) * rate;
        var loss = Align(samples, reference, start, length, rate, amplitude);
        // 先頭のフェード自体が欠けた場合は、最初の有音サンプルからも照合する。
        // 直前がゼロ交差なら1フレーム手前も試す。先頭の無音長は既知でない。
        if (loss is null)
        {
            int first = 0;
            while (first < samples.Length && Math.Abs(samples[first]) < amplitude * SampleTolerance)
                first++;
            if (first != start) loss = Align(samples, reference, first, length, rate, amplitude);
            if (loss is null && first > 0) loss = Align(samples, reference, first - 1, length, rate, amplitude);
        }
        if (loss is null) codes.Add("UNEXPLAINED");
        else if (loss.ObservedFrames > rate * BudgetMs / 1000) codes.Add("LOSS_LIMIT");
        return new ChannelAnalysis(codes, level, quiet, null, tail, tones) { Loss = loss };
    }

    private static float[] ReferencePeriod(int rate)
    {
        var period = new float[4 * rate];
        int fade = rate / 100;
        for (int i = 0; i < rate; i++)
        {
            int edge = Math.Min(i, rate - 1 - i);
            double gain = edge >= fade ? 1 : 0.5 * (1 - Math.Cos(Math.PI * edge / fade));
            period[i] = (float)(gain * Math.Sin(Math.Tau * 440 * i / rate));
            period[2 * rate + i] = (float)(gain * Math.Sin(Math.Tau * 880 * i / rate));
        }
        return period;
    }

    // RMS の立ち上がりは ms 単位。最初のフェードを使いサンプル単位に合わせる。
    private static int FindStart(ReadOnlySpan<float> samples, float[] reference, int rate, double amplitude, int onsetMs)
    {
        int onset = onsetMs * rate / 1000;
        int best = 0;
        double minimum = double.PositiveInfinity;
        int left = Math.Max(0, onset - rate / 100);
        int right = Math.Min(samples.Length, onset + rate / 100);
        for (int start = left; start <= onset + rate / 200; start++)
        {
            double error = 0;
            for (int i = left; i < right && error < minimum; i++)
            {
                double diff = samples[i] / amplitude - (i < start ? 0 : reference[i - start]);
                error += diff * diff;
            }
            if (error < minimum)
            {
                minimum = error;
                best = start;
            }
        }
        return best;
    }

    private static ObservedLoss? Align(ReadOnlySpan<float> samples, float[] reference, int start,
        int length, int rate, double amplitude)
    {
        // 48 kHz は 1 ms 刻み。44.1 kHz では整数フレームになる 10 ms 刻み。
        int step = rate == 48000 ? 48 : 441;
        int budget = rate * BudgetMs / 1000;
        if (samples.Length - start < length - budget) return null;
        const int invalid = int.MaxValue;
        // 各短縮量について、ここまでの全サンプルと一致する最小の無音置換量を保持。
        Span<int> muted = stackalloc int[budget / step + 1];
        muted.Fill(invalid);
        muted[0] = 0;
        int silentStart = 0, silentEnd = 0;
        bool silent = false;
        for (int i = 0; i < samples.Length; i++)
        {
            double value = samples[i] / amplitude;
            if (i >= silentEnd && Math.Abs(value) < 0.001)
            {
                silentStart = i;
                silentEnd = i + 1;
                while (silentEnd < samples.Length && Math.Abs(samples[silentEnd]) < amplitude * 0.001)
                    silentEnd++;
                silent = silentEnd - i >= rate / 1000;
            }
            int least = invalid;
            bool matched = false;
            for (int j = 0; j < muted.Length; j++)
            {
                // 同じ位置を保つか、直前までのより小さい短縮量から前に飛べる。
                least = Math.Min(least, muted[j]);
                int frame = i - start + j * step;
                bool inTone = frame >= 0 && frame < length && frame / rate % 2 == 0;
                double expected = inTone ? reference[frame % reference.Length] : 0;
                if (least == invalid)
                    muted[j] = invalid;
                else if (silent && i < silentEnd && inTone &&
                    (Math.Abs(expected) > SampleTolerance || (frame % rate >= rate / 100 && frame % rate < rate - rate / 100)))
                {
                    // 置換直後の元のサンプルもゼロなら、無音が1フレーム長く見える。
                    bool crossing = i == silentEnd - 1 && (silentEnd - silentStart) % step == 1 &&
                        Math.Abs(expected) < 0.001;
                    muted[j] = crossing ? least : least + 1;
                }
                else if (Math.Abs(value - expected) <= (inTone ? SampleTolerance : 0.003))
                    muted[j] = least;
                else
                    muted[j] = invalid;
                matched |= muted[j] != invalid;
            }
            if (!matched) return null;
        }

        ObservedLoss? best = null;
        for (int j = 0; j < muted.Length; j++)
        {
            int compressed = j * step;
            if (muted[j] == invalid || samples.Length - start + compressed < length) continue;
            var candidate = new ObservedLoss(compressed, muted[j]);
            if (best is null || candidate.ObservedFrames < best.ObservedFrames)
                best = candidate;
        }
        return best;
    }
}
