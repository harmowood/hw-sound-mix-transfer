using System.Buffers.Binary;
using System.Numerics;

namespace HwSoundMix.TestTone;

internal static class RecordingSignal
{
    private const double Radians = 2 * Math.PI / 48000;
    private const int LeakWindow = 48000;

    public static (long? Start, long? End, Complex[] Components) Scan(
        Stream stream, long samples, RecordingCheckOptions options, bool measureLeak)
    {
        int length = options.SyncMs * 48;
        var window = new ToneWindow(length, options.SyncFreq * Radians);
        var first = new Burst();
        var last = new Burst();
        double omega = Radians * options.ExcludeFreq.GetValueOrDefault();
        Complex step = Complex.FromPolarCoordinates(1, omega);
        Complex[] components = measureLeak ? new Complex[(samples + LeakWindow - 1) / LeakWindow] : [];
        byte[] buffer = new byte[16384];
        for (long offset = 0; offset < samples;)
        {
            // 窓の境界で読み取りを区切る。無音を飛ばしても全音源の窓番号と位相をそろえる。
            int within = (int)(offset % LeakWindow);
            int count = (int)Math.Min(Math.Min(buffer.Length / 2, LeakWindow - within), samples - offset);
            var chunk = buffer.AsSpan(0, 2 * count);
            stream.ReadExactly(chunk);
            if (!window.Empty || chunk.ContainsAnyExcept((byte)0))
            {
                Complex phase = Complex.FromPolarCoordinates(1, within * omega);
                Complex component = Complex.Zero;
                for (int i = 0; i < count; i++)
                {
                    short x = BinaryPrimitives.ReadInt16LittleEndian(chunk[(2 * i)..]);
                    if (measureLeak)
                    {
                        component += x * phase;
                        phase *= step;
                    }
                    double purity = window.Push(x);
                    long position = offset + i + 1 - length;
                    if (position >= 0 && purity >= 0.9)
                    {
                        if (position + length <= samples / 2) first.Observe(position, purity);
                        if (position >= samples / 2) last.Observe(position, purity);
                    }
                }
                if (measureLeak) components[offset / LeakWindow] += component;
            }
            offset += count;
        }
        for (int i = 0; i < components.Length; i++)
        {
            long count = Math.Min(LeakWindow, samples - (long)i * LeakWindow);
            components[i] *= 2.0 / (32768 * count);
        }
        return (first.Position(length), last.Position(length), components);
    }

    // 各半区間に孤立したバーストを1個ずつ要求する。連続音を同期音と誤認しない。
    private sealed class Burst
    {
        private long? first;
        private long last, best;
        private double peak;

        public void Observe(long position, double purity)
        {
            first ??= position;
            last = position;
            // ゼロクロスで隣り合う同点窓では先頭を採る。
            if (purity > peak + 1e-9)
            {
                peak = purity;
                best = position;
            }
        }

        public long? Position(int length) => last - first <= length / 2 ? best : null;
    }

    // 1サンプルずつ窓をずらし、正弦・余弦への最小二乗射影が全エネルギーに占める比率を求める。
    // 整数周期でない場合も位相に依存しないよう、2基底の内積を含める。
    private sealed class ToneWindow
    {
        private readonly short[] ring;
        private readonly Complex rotate, tail;
        private readonly double cc, ss, cs, determinant;
        private Complex projection;
        private int index;
        private long energy;
        public bool Empty => energy == 0;

        public ToneWindow(int length, double omega)
        {
            ring = new short[length];
            rotate = Complex.FromPolarCoordinates(1, -omega);
            tail = Complex.FromPolarCoordinates(1, (length - 1) * omega);
            for (int i = 0; i < length; i++)
            {
                var (sin, cos) = Math.SinCos(i * omega);
                ss += sin * sin;
                cc += cos * cos;
                cs += sin * cos;
            }
            determinant = cc * ss - cs * cs;
        }

        public double Push(short x)
        {
            short old = ring[index];
            ring[index] = x;
            if (++index == ring.Length) index = 0;
            energy += (long)x * x - (long)old * old;
            projection = energy == 0 ? Complex.Zero : (projection - old) * rotate + x * tail;
            if (energy < ring.Length) return 0;
            double a = projection.Real, b = projection.Imaginary;
            return (ss * a * a + cc * b * b - 2 * cs * a * b) / (determinant * energy);
        }
    }
}
