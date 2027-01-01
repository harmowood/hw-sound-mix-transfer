using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.TestTone.Tests;

[TestClass]
public sealed class RepeatTests
{
    private const int Rate = 48000;
    private const int Packet = 480;
    private const int Lead = 12345;

    private static float[] Record()
    {
        float[] tone = TestToneGenerator.Generate().Select(s => s / 32768f).ToArray();
        return [.. new float[Lead], .. tone, .. new float[Rate], .. tone, .. new float[3 * Rate]];
    }

    private static ChannelAnalysis Analyze(float[] data) => ToneAnalyzer.Analyze(data, Rate, 2.5, 2);

    private static float[] Cut(float[] data, int at, int length = Packet) => [.. data[..at], .. data[(at + length)..]];

    [TestMethod]
    [DataRow(0, 0)]
    [DataRow(9, Packet)]
    [DataRow(57, Packet * 2)]
    [DataRow(200, Packet)]
    [DataRow(409, Packet * 2)]
    [DataRow(650, Packet)]
    [DataRow(200, Packet * 3)]
    [DataRow(Rate / 2 + 10, 48)]
    [DataRow(Rate / 2 + 10, 30 * 48)]
    [DataRow(Rate / 2, Packet)]
    [DataRow(Rate / 2 + 137, Packet * 2)]
    [DataRow(Rate - Packet, Packet)]
    [DataRow(Rate - Packet / 2, Packet)]
    [DataRow(Rate, Packet)]
    [DataRow(Rate + Rate / 2, Packet)]
    [DataRow(2 * Rate, Packet)]
    [DataRow(3 * Rate + 124, Packet)]
    [DataRow(6 * Rate + Rate / 2, Packet)]
    public void RecognizesCompressedTime(int at, int frames)
    {
        var result = Analyze(Cut(Record(), Lead + at, frames));
        Assert.IsEmpty(result.Codes, string.Join(",", result.Codes));
        Assert.HasCount(4, result.Segments);
        Assert.AreEqual(frames, result.Loss!.CompressedFrames);
        Assert.AreEqual(0, result.Loss.SilencedFrames);
    }

    [TestMethod]
    [DataRow(Rate / 2, Packet)]
    [DataRow(Rate / 2 + 1, Packet)]
    [DataRow(Rate / 2 + 1, Packet * 3)]
    [DataRow(Rate / 2 - Packet, Packet)]
    [DataRow(Rate / 2, 1200)]
    [DataRow(2 * Rate + 3277, Packet * 2)]
    [DataRow(4 * Rate + 12000, Packet)]
    public void RecognizesSilentReplacement(int at, int frames)
    {
        var data = Record();
        data.AsSpan(Lead + at, frames).Clear();
        var result = Analyze(data);
        Assert.IsEmpty(result.Codes);
        Assert.AreEqual(0, result.Loss!.CompressedFrames);
        Assert.AreEqual(frames, result.Loss.SilencedFrames);
    }

    [TestMethod]
    [DataRow(2 * Rate + 200)]
    [DataRow(3 * Rate - 2 * Packet - 200)]
    public void AcceptsSilentReplacementBesideFadeFragment(int at)
    {
        var data = Record();
        data.AsSpan(Lead + at, 2 * Packet).Clear();
        var result = Analyze(data);
        Assert.IsTrue(result.QuietDb > -50);
        Assert.IsEmpty(result.Codes, string.Join(",", result.Codes));
        Assert.AreEqual(0, result.Loss!.CompressedFrames);
        // 置換した960フレームのうち、フェード内の3フレームは元の振幅も許容誤差以内。
        Assert.AreEqual(957, result.Loss.SilencedFrames);
    }

    [TestMethod]
    public void ReportsUnexplainedNoiseBetweenTones()
    {
        var data = Record();
        data.AsSpan(Lead + Rate + 5000, Packet).Fill(0.005f);
        var result = Analyze(data);
        Assert.HasCount(4, result.Segments);
        Assert.Contains("NOISE", result.Codes);
        Assert.IsNull(result.Loss);
    }

    [TestMethod]
    [DataRow(1440, true)]
    [DataRow(1441, false)]
    public void ChecksVisibleSilenceAtSingleFrameBoundary(int frames, bool pass)
    {
        var data = Record();
        data.AsSpan(Lead + 17013, frames).Clear();
        var result = Analyze(data);
        Assert.AreEqual(pass, result.Codes.Count == 0);
        Assert.AreEqual(frames, result.Loss!.SilencedFrames);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(7 * Rate - Packet)]
    public void DetectsMissingFadeEvenIfLeadOrTailHidesTimeShift(int offset)
    {
        var result = Analyze(Cut(Record(), Lead + offset));
        Assert.IsEmpty(result.Codes);
        Assert.IsTrue(result.Loss!.ObservedFrames > 0);
    }

    [TestMethod]
    public void CannotObserveZerosReplacingZeros()
    {
        var data = Record();
        data.AsSpan(Lead + Rate + 123, Packet).Clear();
        var result = Analyze(data);
        Assert.IsEmpty(result.Codes);
        Assert.IsFalse(result.Loss!.SilenceReplacementInQuietObservable);
        Assert.AreEqual(0, result.Loss.ObservedFrames);
    }

    [TestMethod]
    [DataRow(1, true)]
    [DataRow(2, false)]
    public void SharesBudgetAcrossDifferentTonesAndKindsOfLoss(int mutedPackets, bool pass)
    {
        var data = Record();
        data.AsSpan(Lead + 6 * Rate + 9000, mutedPackets * Packet).Clear();
        data = Cut(data, Lead + 3 * Rate + 3000);
        data = Cut(data, Lead + 3000);
        var result = Analyze(data);
        Assert.AreEqual(pass, result.Codes.Count == 0);
        Assert.AreEqual((2 + mutedPackets) * Packet, result.Loss!.ObservedFrames);
        if (!pass) Assert.Contains("LOSS_LIMIT", result.Codes);
    }

    [TestMethod]
    [DataRow(44100 / 2)]
    [DataRow(200)]
    public void AlignsAt44100WithOneMissingPacket(int at)
    {
        const int rate = 44100;
        var data = new float[7 * rate];
        for (int tone = 0; tone < 4; tone++)
        {
            int hz = tone % 2 == 0 ? 440 : 880;
            for (int i = 0; i < rate; i++)
            {
                double edge = Math.Min(441, Math.Min(i, rate - 1 - i));
                data[2 * tone * rate + i] = (float)(0.05 * (1 - Math.Cos(Math.PI * edge / 441)) *
                    Math.Sin(Math.Tau * hz * i / rate));
            }
        }
        var result = ToneAnalyzer.Analyze(Cut(data, at, 441), rate, repeat: 2);
        Assert.IsEmpty(result.Codes);
        Assert.AreEqual(441, result.Loss!.CompressedFrames);
    }

    [TestMethod]
    public void AcceptsThirtyRepeatsWithOneSecondOfLeadAtFileLimit()
    {
        float[] samples = new float[120 * Rate];
        float[] tone = TestToneGenerator.Generate().Select(s => s / 32768f).ToArray();
        for (int i = 0; i < 30; i++) tone.CopyTo(samples, (4 * i + 1) * Rate);
        var result = ToneAnalyzer.Analyze(samples, Rate, repeat: 30);
        Assert.IsEmpty(result.Codes);
        Assert.AreEqual(0, result.Loss!.ObservedFrames);
    }

    [TestMethod]
    [DataRow("repeat")]
    [DataRow("extra gap")]
    [DataRow("swap")]
    [DataRow("mix")]
    [DataRow("replay")]
    [DataRow("tail")]
    [DataRow("distort before")]
    [DataRow("distort after")]
    [DataRow("too many cuts")]
    [DataRow("insert silence")]
    public void RejectsUnexplainedChanges(string change)
    {
        var data = Record();
        int middle = Lead + Rate / 2;
        switch (change)
        {
            case "repeat": data = [.. data[..middle], .. data[(middle - Packet)..]]; break;
            case "extra gap": data = [.. data[..(middle + Rate)], .. new float[Packet], .. data[(middle + Rate)..]]; break;
            case "swap":
                data.AsSpan(Lead + 2 * Rate, Rate).CopyTo(data.AsSpan(Lead));
                data.AsSpan(Lead + 4 * Rate, Rate).CopyTo(data.AsSpan(Lead + 2 * Rate));
                break;
            case "mix":
                for (int i = 0; i < Rate; i++) data[Lead + i] += data[Lead + 2 * Rate + i] / 10;
                break;
            case "replay": Array.Copy(data, middle, data, middle + Rate, Packet); break;
            case "tail": data = data[..^Rate]; break;
            case "distort before":
            case "distort after":
                data[middle + (change == "distort before" ? -1000 : 1000)] += 0.04f;
                data = Cut(data, middle);
                break;
            case "too many cuts": data = Cut(Cut(data, middle + 4 * Rate, 2 * Packet), middle, 2 * Packet); break;
            case "insert silence": data = [.. data[..middle], .. new float[Packet], .. data[middle..]]; break;
        }
        Assert.IsNotEmpty(Analyze(data).Codes);
    }
}
