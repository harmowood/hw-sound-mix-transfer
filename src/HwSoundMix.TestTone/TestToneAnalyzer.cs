namespace HwSoundMix.TestTone;

public static class TestToneAnalyzer
{
    public static AnalysisResult Analyze(IReadOnlyList<double[]> channels, int sampleRate, double minTailSec = 0.0)
    {
        ArgumentNullException.ThrowIfNull(channels);
        if (channels.Count is < 1 or > 2)
        {
            throw new ArgumentOutOfRangeException(nameof(channels), "Only 1 or 2 channels are supported.");
        }

        if (sampleRate is not (44_100 or 48_000))
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "Only 44100 Hz or 48000 Hz is supported.");
        }

        if (double.IsNaN(minTailSec) || double.IsInfinity(minTailSec) || minTailSec < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(minTailSec), "minTailSec must be a finite non-negative number.");
        }

        var results = new ChannelAnalysis[channels.Count];
        for (int i = 0; i < channels.Count; i++)
        {
            results[i] = AnalyzeChannel(channels[i], sampleRate, minTailSec);
        }

        return new AnalysisResult(sampleRate, results);
    }

    public static ChannelAnalysis AnalyzeChannel(ReadOnlySpan<double> samples, int sampleRate, double minTailSec = 0.0)
    {
        var codes = new List<string>();
        int n = samples.Length;
        int frameCount = (int)Math.Floor(n * 1000.0 / sampleRate);

        if (n == 0 || frameCount == 0)
        {
            codes.Add(FailureCodes.NoSignal);
            return new ChannelAnalysis(codes, TestToneConstants.NoiseFloorDbfs, null, null, null, Array.Empty<SegmentAnalysis>());
        }

        // Step 1: 10 ms centered RMS window, 1 ms step, zero-padded outside file bounds.
        int windowSamples = (int)Math.Round(0.010 * sampleRate);
        int halfWindow = windowSamples / 2;

        var prefixSq = new double[n + 1];
        for (int i = 0; i < n; i++)
        {
            double s = samples[i];
            prefixSq[i + 1] = prefixSq[i] + s * s;
        }

        var rmsLinear = new double[frameCount];
        var rmsDbfs = new double[frameCount];
        double maxRmsLinear = 0.0;
        double maxRmsDbfs = TestToneConstants.NoiseFloorDbfs;

        for (int m = 0; m < frameCount; m++)
        {
            int center = (int)Math.Round(m * (double)sampleRate / 1000.0);
            int start = center - halfWindow;
            int end = start + windowSamples;
            int clampedStart = Math.Max(0, start);
            int clampedEnd = Math.Min(n, end);

            double sumSq = clampedEnd > clampedStart ? prefixSq[clampedEnd] - prefixSq[clampedStart] : 0.0;
            double rms = Math.Sqrt(Math.Max(0.0, sumSq) / windowSamples);
            double db = rms > 0.0 ? 20.0 * Math.Log10(rms) : TestToneConstants.NoiseFloorDbfs;
            if (db < TestToneConstants.NoiseFloorDbfs)
            {
                db = TestToneConstants.NoiseFloorDbfs;
            }

            rmsLinear[m] = rms;
            rmsDbfs[m] = db;

            if (rms > maxRmsLinear)
            {
                maxRmsLinear = rms;
            }

            if (db > maxRmsDbfs)
            {
                maxRmsDbfs = db;
            }
        }

        if (maxRmsDbfs < TestToneConstants.MinSignalLevelDbfs)
        {
            codes.Add(FailureCodes.NoSignal);
            return new ChannelAnalysis(codes, maxRmsDbfs, null, null, null, Array.Empty<SegmentAnalysis>());
        }

        // Step 2: Contiguous runs with RMS >= L / 2.
        double threshold = maxRmsLinear * 0.5;
        var rawSegments = new List<(int StartMs, int LengthMs)>();
        int runStart = -1;
        for (int m = 0; m < frameCount; m++)
        {
            if (rmsLinear[m] >= threshold)
            {
                if (runStart < 0)
                {
                    runStart = m;
                }
            }
            else if (runStart >= 0)
            {
                rawSegments.Add((runStart, m - runStart));
                runStart = -1;
            }
        }

        if (runStart >= 0)
        {
            rawSegments.Add((runStart, frameCount - runStart));
        }

        if (rawSegments.Count != 2)
        {
            codes.Add(FailureCodes.Segments);
        }

        // Step 3: Quiet regions (excluding each segment and +-20 ms around it).
        var excluded = new bool[frameCount];
        foreach (var (startMs, lengthMs) in rawSegments)
        {
            int exStart = Math.Max(0, startMs - TestToneConstants.ExclusionMarginMs);
            int exEnd = Math.Min(frameCount, startMs + lengthMs + TestToneConstants.ExclusionMarginMs);
            for (int m = exStart; m < exEnd; m++)
            {
                excluded[m] = true;
            }
        }

        double? quietDb = null;
        double maxQuietDbfs = double.NegativeInfinity;
        bool hasQuietFrame = false;
        for (int m = 0; m < frameCount; m++)
        {
            if (!excluded[m])
            {
                hasQuietFrame = true;
                if (rmsDbfs[m] > maxQuietDbfs)
                {
                    maxQuietDbfs = rmsDbfs[m];
                }
            }
        }

        if (hasQuietFrame)
        {
            quietDb = maxQuietDbfs - maxRmsDbfs;
            if (quietDb > TestToneConstants.MaxQuietRelativeDb)
            {
                codes.Add(FailureCodes.Noise);
            }
        }

        if (rawSegments.Count != 2)
        {
            var partialSegments = rawSegments
                .Select(s => new SegmentAnalysis(s.StartMs, s.LengthMs, null, null))
                .ToArray();
            return new ChannelAnalysis(codes, maxRmsDbfs, quietDb, null, null, partialSegments);
        }

        // Step 4: Segment length and gap length.
        var seg0 = rawSegments[0];
        var seg1 = rawSegments[1];

        if (Math.Abs(seg0.LengthMs - TestToneConstants.ExpectedToneLengthMs) > TestToneConstants.ToneLengthToleranceMs ||
            Math.Abs(seg1.LengthMs - TestToneConstants.ExpectedToneLengthMs) > TestToneConstants.ToneLengthToleranceMs)
        {
            codes.Add(FailureCodes.ToneLength);
        }

        int gapMs = seg1.StartMs - (seg0.StartMs + seg0.LengthMs);
        if (Math.Abs(gapMs - TestToneConstants.ExpectedGapLengthMs) > TestToneConstants.GapLengthToleranceMs)
        {
            codes.Add(FailureCodes.GapLength);
        }

        // Step 5: Tail silence length after second segment.
        double totalSec = (double)n / sampleRate;
        double seg1EndSec = (seg1.StartMs + seg1.LengthMs) / 1000.0;
        double tailSec = Math.Max(0.0, totalSec - seg1EndSec);
        if (tailSec < minTailSec)
        {
            codes.Add(FailureCodes.Tail);
        }

        // Steps 6 & 7: Frequency and distortion/dropout residual.
        double[] expectedFreqs = [TestToneConstants.FirstFrequencyHz, TestToneConstants.SecondFrequencyHz];
        var segments = new SegmentAnalysis[2];
        bool freqFailed = false;
        bool distortFailed = false;

        for (int i = 0; i < 2; i++)
        {
            var (startMs, lengthMs) = rawSegments[i];
            int trimStart = (int)Math.Round((startMs + TestToneConstants.ExclusionMarginMs) * (double)sampleRate / 1000.0);
            int trimEnd = (int)Math.Round((startMs + lengthMs - TestToneConstants.ExclusionMarginMs) * (double)sampleRate / 1000.0);
            trimStart = Math.Clamp(trimStart, 0, n);
            trimEnd = Math.Clamp(trimEnd, trimStart, n);

            if (trimEnd - trimStart < 8)
            {
                segments[i] = new SegmentAnalysis(startMs, lengthMs, null, null);
                freqFailed = true;
                distortFailed = true;
                continue;
            }

            var (freqHz, residualDb) = EstimateFrequencyAndResidual(samples.Slice(trimStart, trimEnd - trimStart), sampleRate);
            segments[i] = new SegmentAnalysis(startMs, lengthMs, freqHz, residualDb);

            if (Math.Abs(freqHz - expectedFreqs[i]) > TestToneConstants.FrequencyToleranceHz)
            {
                freqFailed = true;
            }

            if (residualDb > TestToneConstants.MaxResidualDb)
            {
                distortFailed = true;
            }
        }

        if (freqFailed)
        {
            codes.Add(FailureCodes.Frequency);
        }

        if (distortFailed)
        {
            codes.Add(FailureCodes.Distort);
        }

        return new ChannelAnalysis(codes, maxRmsDbfs, quietDb, gapMs, tailSec, segments);
    }

    private static (double FrequencyHz, double ResidualDb) EstimateFrequencyAndResidual(
        ReadOnlySpan<double> segment,
        int sampleRate)
    {
        int m = segment.Length;

        // Compute mean and AC signal energy.
        double sumX = 0.0;
        for (int i = 0; i < m; i++)
        {
            sumX += segment[i];
        }

        double meanX = sumX / m;
        double acEnergy = 0.0;
        for (int i = 0; i < m; i++)
        {
            double d = segment[i] - meanX;
            acEnergy += d * d;
        }

        // Coarse peak search via radix-2 FFT with Hann window in [200, 2000] Hz.
        int fftSize = 65_536;
        while (fftSize < m)
        {
            fftSize <<= 1;
        }

        var re = new double[fftSize];
        var im = new double[fftSize];
        double denom = m > 1 ? m - 1 : 1;
        for (int i = 0; i < m; i++)
        {
            double w = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / denom));
            re[i] = (segment[i] - meanX) * w;
        }

        FftInPlace(re, im);

        int minBin = Math.Max(1, (int)Math.Floor(TestToneConstants.MinSearchFrequencyHz * fftSize / sampleRate));
        int maxBin = Math.Min(fftSize / 2 - 1, (int)Math.Ceiling(TestToneConstants.MaxSearchFrequencyHz * fftSize / sampleRate));
        int bestBin = minBin;
        double bestMagSq = -1.0;

        for (int k = minBin; k <= maxBin; k++)
        {
            double magSq = re[k] * re[k] + im[k] * im[k];
            if (magSq > bestMagSq)
            {
                bestMagSq = magSq;
                bestBin = k;
            }
        }

        double coarseFreq = (double)bestBin * sampleRate / fftSize;

        // Fine search: grid scan +-2 Hz around coarse peak, then golden-section refinement.
        double scanLow = Math.Max(TestToneConstants.MinSearchFrequencyHz, coarseFreq - 2.0);
        double scanHigh = Math.Min(TestToneConstants.MaxSearchFrequencyHz, coarseFreq + 2.0);
        const double gridStep = 0.2;

        double bestFreq = coarseFreq;
        double bestRes = double.PositiveInfinity;

        for (double f = scanLow; f <= scanHigh + 1e-9; f += gridStep)
        {
            double clampedF = Math.Min(f, scanHigh);
            double res = EvaluateLeastSquaresResidual(segment, sampleRate, clampedF);
            if (res < bestRes)
            {
                bestRes = res;
                bestFreq = clampedF;
            }
        }

        double a = Math.Max(TestToneConstants.MinSearchFrequencyHz, bestFreq - gridStep);
        double b = Math.Min(TestToneConstants.MaxSearchFrequencyHz, bestFreq + gridStep);
        double invPhi = (Math.Sqrt(5.0) - 1.0) * 0.5;
        double invPhi2 = (3.0 - Math.Sqrt(5.0)) * 0.5;

        double c = a + invPhi2 * (b - a);
        double dPoint = a + invPhi * (b - a);
        double fc = EvaluateLeastSquaresResidual(segment, sampleRate, c);
        double fd = EvaluateLeastSquaresResidual(segment, sampleRate, dPoint);

        while (b - a > 1e-4)
        {
            if (fc < fd)
            {
                b = dPoint;
                dPoint = c;
                fd = fc;
                c = a + invPhi2 * (b - a);
                fc = EvaluateLeastSquaresResidual(segment, sampleRate, c);
            }
            else
            {
                a = c;
                c = dPoint;
                fc = fd;
                dPoint = a + invPhi * (b - a);
                fd = EvaluateLeastSquaresResidual(segment, sampleRate, dPoint);
            }
        }

        double optFreq = 0.5 * (a + b);
        double finalResidual = EvaluateLeastSquaresResidual(segment, sampleRate, optFreq);

        double residualDb;
        if (acEnergy <= 0.0)
        {
            residualDb = 0.0;
        }
        else if (finalResidual <= 0.0)
        {
            residualDb = TestToneConstants.NoiseFloorDbfs;
        }
        else
        {
            residualDb = 10.0 * Math.Log10(finalResidual / acEnergy);
        }

        return (optFreq, residualDb);
    }

    private static double EvaluateLeastSquaresResidual(
        ReadOnlySpan<double> segment,
        int sampleRate,
        double frequencyHz)
    {
        int m = segment.Length;
        double omega = 2.0 * Math.PI * frequencyHz / sampleRate;
        double cosStep = Math.Cos(omega);
        double sinStep = Math.Sin(omega);

        double cosN = 1.0;
        double sinN = 0.0;

        double sumC = 0.0;
        double sumS = 0.0;
        double sumCC = 0.0;
        double sumSS = 0.0;
        double sumCS = 0.0;
        double sumXC = 0.0;
        double sumXS = 0.0;
        double sumX = 0.0;

        for (int n = 0; n < m; n++)
        {
            double x = segment[n];
            sumC += cosN;
            sumS += sinN;
            sumCC += cosN * cosN;
            sumSS += sinN * sinN;
            sumCS += cosN * sinN;
            sumXC += x * cosN;
            sumXS += x * sinN;
            sumX += x;

            double nextCos = cosN * cosStep - sinN * sinStep;
            double nextSin = sinN * cosStep + cosN * sinStep;
            cosN = nextCos;
            sinN = nextSin;
        }

        // Solve 3x3 normal equations for [a, b, c] minimizing sum((x - a*cos - b*sin - c)^2).
        if (!Solve3x3(
                sumCC, sumCS, sumC, sumXC,
                sumCS, sumSS, sumS, sumXS,
                sumC, sumS, m, sumX,
                out double coeffA, out double coeffB, out double coeffC))
        {
            return double.PositiveInfinity;
        }

        // Direct residual pass avoids catastrophic cancellation at very low residual levels.
        cosN = 1.0;
        sinN = 0.0;
        double residualEnergy = 0.0;
        for (int n = 0; n < m; n++)
        {
            double err = segment[n] - (coeffA * cosN + coeffB * sinN + coeffC);
            residualEnergy += err * err;

            double nextCos = cosN * cosStep - sinN * sinStep;
            double nextSin = sinN * cosStep + cosN * sinStep;
            cosN = nextCos;
            sinN = nextSin;
        }

        return residualEnergy;
    }

    private static bool Solve3x3(
        double a00, double a01, double a02, double b0,
        double a10, double a11, double a12, double b1,
        double a20, double a21, double a22, double b2,
        out double x0, out double x1, out double x2)
    {
        double[,] mat =
        {
            { a00, a01, a02, b0 },
            { a10, a11, a12, b1 },
            { a20, a21, a22, b2 }
        };

        for (int col = 0; col < 3; col++)
        {
            int pivot = col;
            double maxVal = Math.Abs(mat[col, col]);
            for (int row = col + 1; row < 3; row++)
            {
                double val = Math.Abs(mat[row, col]);
                if (val > maxVal)
                {
                    maxVal = val;
                    pivot = row;
                }
            }

            if (maxVal < 1e-12)
            {
                x0 = x1 = x2 = 0.0;
                return false;
            }

            if (pivot != col)
            {
                for (int k = col; k < 4; k++)
                {
                    (mat[col, k], mat[pivot, k]) = (mat[pivot, k], mat[col, k]);
                }
            }

            double diag = mat[col, col];
            for (int row = col + 1; row < 3; row++)
            {
                double factor = mat[row, col] / diag;
                for (int k = col; k < 4; k++)
                {
                    mat[row, k] -= factor * mat[col, k];
                }
            }
        }

        x2 = mat[2, 3] / mat[2, 2];
        x1 = (mat[1, 3] - mat[1, 2] * x2) / mat[1, 1];
        x0 = (mat[0, 3] - mat[0, 1] * x1 - mat[0, 2] * x2) / mat[0, 0];
        return true;
    }

    private static void FftInPlace(double[] re, double[] im)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1)
            {
                j ^= bit;
            }

            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            double angle = -2.0 * Math.PI / len;
            double wLenRe = Math.Cos(angle);
            double wLenIm = Math.Sin(angle);

            for (int i = 0; i < n; i += len)
            {
                double wRe = 1.0;
                double wIm = 0.0;
                int half = len >> 1;
                for (int j = 0; j < half; j++)
                {
                    int u = i + j;
                    int v = u + half;
                    double tRe = re[v] * wRe - im[v] * wIm;
                    double tIm = re[v] * wIm + im[v] * wRe;
                    re[v] = re[u] - tRe;
                    im[v] = im[u] - tIm;
                    re[u] += tRe;
                    im[u] += tIm;

                    double nextWRe = wRe * wLenRe - wIm * wLenIm;
                    wIm = wRe * wLenIm + wIm * wLenRe;
                    wRe = nextWRe;
                }
            }
        }
    }
}
