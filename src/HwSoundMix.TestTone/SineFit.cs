using System.Numerics;

namespace HwSoundMix.TestTone;

internal static class SineFit
{
    private const int MinHz = 200;
    private const int MaxHz = 2000;

    public static (double? Frequency, double? ResidualDb) Measure(ReadOnlySpan<float> samples, int rate)
    {
        double sum = 0;
        double squares = 0;
        foreach (double sample in samples)
        {
            sum += sample;
            squares += sample * sample;
        }
        double mean = sum / samples.Length;
        double signalPower = squares - sum * mean;
        if (signalPower <= 0)
            return (null, null);

        // Find the strongest spectral peak, then refine its location against the original samples.
        int size = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(samples.Length, 2048));
        var spectrum = new Complex[size];
        for (int i = 0; i < samples.Length; i++)
        {
            double window = 0.5 * (1 - Math.Cos(Math.Tau * i / (samples.Length - 1)));
            spectrum[i] = (samples[i] - mean) * window;
        }
        Transform(spectrum);

        double binHz = (double)rate / size;
        int bestBin = (int)Math.Floor(MinHz / binHz);
        for (int i = bestBin + 1; i <= Math.Ceiling(MaxHz / binHz); i++)
        {
            if (spectrum[i].Magnitude > spectrum[bestBin].Magnitude)
                bestBin = i;
        }

        double low = Math.Max(MinHz, (bestBin - 1) * binHz);
        double high = Math.Min(MaxHz, (bestBin + 1) * binHz);
        while (high - low > 0.0001)
        {
            double left = (2 * low + high) / 3;
            double right = (low + 2 * high) / 3;
            if (ExplainedPower(samples, rate, mean, left) >= ExplainedPower(samples, rate, mean, right))
                high = right;
            else
                low = left;
        }

        double frequency = (low + high) / 2;
        double residualRatio = 1 - ExplainedPower(samples, rate, mean, frequency) / signalPower;
        // Keep roundoff in the power subtraction from producing a non-finite dB value.
        return (frequency, 10 * Math.Log10(Math.Max(residualRatio, 1e-15)));
    }

    private static double ExplainedPower(ReadOnlySpan<float> samples, int rate, double mean, double hz)
    {
        double step = Math.Tau * hz / rate;
        (double sinStep, double cosStep) = Math.SinCos(step);
        double sin = 0, cos = 1;
        double sumSin = 0, sumCos = 0, ss = 0, cc = 0, sc = 0, ys = 0, yc = 0;

        foreach (double sample in samples)
        {
            double centered = sample - mean;
            sumSin += sin;
            sumCos += cos;
            ss += sin * sin;
            cc += cos * cos;
            sc += sin * cos;
            ys += centered * sin;
            yc += centered * cos;
            (sin, cos) = (sin * cosStep + cos * sinStep, cos * cosStep - sin * sinStep);
        }

        // Centering the sine and cosine columns accounts for the fitted DC term.
        ss -= sumSin * sumSin / samples.Length;
        cc -= sumCos * sumCos / samples.Length;
        sc -= sumSin * sumCos / samples.Length;
        double determinant = ss * cc - sc * sc;
        return determinant > 0 ? (cc * ys * ys - 2 * sc * ys * yc + ss * yc * yc) / determinant : 0;
    }

    private static void Transform(Span<Complex> bins)
    {
        for (int i = 1, reversed = 0; i < bins.Length; i++)
        {
            int bit = bins.Length / 2;
            while ((reversed & bit) != 0)
            {
                reversed ^= bit;
                bit /= 2;
            }
            reversed ^= bit;
            if (i < reversed)
                (bins[i], bins[reversed]) = (bins[reversed], bins[i]);
        }

        for (int width = 2; width <= bins.Length; width *= 2)
        {
            var step = Complex.FromPolarCoordinates(1, -Math.Tau / width);
            int half = width / 2;
            for (int start = 0; start < bins.Length; start += width)
            {
                Complex rotation = Complex.One;
                for (int j = start; j < start + half; j++)
                {
                    Complex even = bins[j];
                    Complex odd = rotation * bins[j + half];
                    bins[j] = even + odd;
                    bins[j + half] = even - odd;
                    rotation *= step;
                }
            }
        }
    }
}
