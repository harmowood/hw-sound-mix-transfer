namespace HwSoundMix.M4.Acceptance.Tests;

internal static class Signals
{
    public const float Amplitude = 0.1f;

    // どの2つも互いに素。整数Hzなので、1秒の窓では互いに直交する。マイク、アプリ1〜5、検査用アプリ6の順。
    public static readonly int[] Hz = [401, 503, 701, 907, 1103, 1301, 1709];
    public static readonly float[][] Tones = Hz.Select(hz => Tone(hz, Amplitude)).ToArray();
    public static readonly float[] Silence = new float[MixFormat.SampleRate];

    public static float[] Tone(int hz, float amplitude) => Enumerable.Range(0, MixFormat.SampleRate)
        .Select(n => (float)(amplitude * Math.Sin(2 * Math.PI * hz * n / MixFormat.SampleRate))).ToArray();

    // 1秒の窓に含まれる、指定した周波数の振幅。
    public static double AmplitudeAt(ReadOnlySpan<float> second, int hz)
    {
        Assert.AreEqual(MixFormat.SampleRate, second.Length);
        double re = 0, im = 0;
        for (int n = 0; n < second.Length; n++)
        {
            double angle = 2 * Math.PI * hz * n / MixFormat.SampleRate;
            re += second[n] * Math.Cos(angle);
            im += second[n] * Math.Sin(angle);
        }
        return 2 * Math.Sqrt(re * re + im * im) / second.Length;
    }

    public static void AssertIdentical(float[] expected, float[] actual, string name)
    {
        Assert.AreEqual(expected.Length, actual.Length, name);
        for (int n = 0; n < actual.Length; n++)
            if (expected[n] != actual[n])
                Assert.Fail($"{name}：{n}番目の音が違います。期待値{expected[n]}、実測値{actual[n]}");
    }

    // 選んだ音の和と全サンプルを比べる。fedは音源ごとに渡した長さで、その後は無音になる。
    public static void AssertContinuous(FiveAppsRig rig, int output, IReadOnlyDictionary<int, int>? fed = null)
    {
        string id = FiveAppsRig.OutputIds[output];
        float[] actual = rig.Recorded(id);
        Assert.AreEqual(rig.Blocks * MixFormat.BlockFrames, actual.Length, id);
        for (int n = 0; n < actual.Length; n++)
        {
            int at = n - FiveAppsRig.DelayFrames;
            float expected = 0;
            for (int s = 0; at >= 0 && s <= FiveAppsRig.AppCount; s++)
                if (FiveAppsRig.Selected(s, output) && (fed is null || !fed.TryGetValue(s, out int end) || at < end))
                    expected += Tones[s][at % MixFormat.SampleRate];
            if (!(MathF.Abs(expected - actual[n]) <= 1e-5f))
                Assert.Fail($"{id}：{n}番目の音が違います。期待値{expected}、実測値{actual[n]}");
        }
    }
}
