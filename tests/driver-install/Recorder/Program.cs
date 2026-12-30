// 検証環境で録音デバイスから録音し、WAVと測定値を出す。録音アプリの代わりに使う。
// 録音はWindows標準のwaveIn（共有モード）で、48 kHz・モノラルに固定する。
// 16ビットで受け取るとWindowsが±1の雑音（ディザー）を加えるため、32ビット浮動小数点で受け取る。
// WAVには16ビットPCMへ丸めて書く。
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

const int SampleRate = 48000;
const int BlockFrames = SampleRate / 20;
const int BlockCount = 20;
const float SoundThreshold = 0.001f; // -60 dBFS

if (args is ["list"])
{
    if (!TryGetDeviceNames(out List<string> names, out string? listError))
    {
        Console.Error.WriteLine(listError);
        return 1;
    }
    foreach (string name in names)
        Console.WriteLine(name);
    return 0;
}

if (args is not ["record", var wanted, var secondsText, var path] ||
    !int.TryParse(secondsText, NumberStyles.None, CultureInfo.InvariantCulture, out int seconds) || seconds is < 1 or > 120)
{
    Console.Error.WriteLine("hwrec list");
    Console.Error.WriteLine("hwrec record <device name> <seconds 1-120> <file.wav>");
    return 2;
}

if (!TryGetDeviceNames(out List<string> deviceNames, out string? enumError))
    return Report(new { result = "error", error = enumError }, 3);
int device = deviceNames.FindIndex(name => name == wanted);
if (device < 0)
    return Report(new { result = "error", error = "NO_DEVICE" }, 3);

var format = new WaveFormat
{
    FormatTag = 3, Channels = 1, SamplesPerSec = SampleRate, AvgBytesPerSec = SampleRate * 4, BlockAlign = 4, BitsPerSample = 32
};
uint code = Native.waveInOpen(out nint handle, (uint)device, in format, 0, 0, 0);
if (code != 0)
    return Report(new { result = "error", error = $"waveInOpen {code}" }, 3);

int blockBytes = BlockFrames * 4;
uint headerSize = (uint)Marshal.SizeOf<WaveHeader>();
nint[] headers = new nint[BlockCount];
nint[] buffers = new nint[BlockCount];
var samples = new List<float>(SampleRate * seconds);
var block = new float[BlockFrames];
var startedUtc = DateTime.UtcNow;
string? error = null;
bool started = false;
try
{
    for (int i = 0; i < BlockCount && error is null; i++)
    {
        buffers[i] = Marshal.AllocHGlobal(blockBytes);
        headers[i] = Marshal.AllocHGlobal((int)headerSize);
        Marshal.StructureToPtr(new WaveHeader { Data = buffers[i], BufferLength = (uint)blockBytes }, headers[i], false);
        error = Check("waveInPrepareHeader", Native.waveInPrepareHeader(handle, headers[i], headerSize)) ??
            Check("waveInAddBuffer", Native.waveInAddBuffer(handle, headers[i], headerSize));
    }

    if (error is null)
    {
        startedUtc = DateTime.UtcNow;
        error = Check("waveInStart", Native.waveInStart(handle));
    }
    if (error is null)
    {
        started = true;
        Report(new { startedUtc = startedUtc.ToString("O", CultureInfo.InvariantCulture) }, 0);
    }

    long lastBlock = Environment.TickCount64;
    for (int next = 0; error is null && samples.Count < SampleRate * seconds;)
    {
        var header = Marshal.PtrToStructure<WaveHeader>(headers[next]);
        if ((header.Flags & 1) == 0)
        {
            // デバイスが消えると、完了通知が来なくなることがある。
            if (Environment.TickCount64 - lastBlock > 3000)
                error = "STALLED";
            Thread.Sleep(5);
            continue;
        }
        int count = Math.Min((int)header.BytesRecorded / 4, Math.Min(BlockFrames, SampleRate * seconds - samples.Count));
        Marshal.Copy(header.Data, block, 0, count);
        samples.AddRange(block.AsSpan(0, count));
        lastBlock = Environment.TickCount64;
        error = Check("waveInAddBuffer", Native.waveInAddBuffer(handle, headers[next], headerSize));
        next = (next + 1) % BlockCount;
    }
}
finally
{
    // 録音を止めてバッファーを戻させてから、解放して閉じる。
    string? reset = Check("waveInReset", Native.waveInReset(handle));
    error ??= reset;
    bool unprepared = true;
    for (int i = 0; i < BlockCount; i++)
    {
        if (headers[i] == 0)
            continue;
        string? failure = Check("waveInUnprepareHeader", Native.waveInUnprepareHeader(handle, headers[i], headerSize));
        unprepared &= failure is null;
        error ??= failure;
    }
    string? close = Check("waveInClose", Native.waveInClose(handle));
    error ??= close;
    // Windowsがまだ使っているおそれがあるメモリーは解放しない。
    for (int i = 0; unprepared && i < BlockCount; i++)
    {
        Marshal.FreeHGlobal(headers[i]);
        Marshal.FreeHGlobal(buffers[i]);
    }
}

if (!started)
    return Report(new { result = "error", error }, 3);

WriteWave(path, samples);

int firstSound = -1, lastSound = -1;
double maxAbs = 0, squares = 0;
for (int i = 0; i < samples.Count; i++)
{
    double value = Math.Abs(samples[i]);
    maxAbs = Math.Max(maxAbs, value);
    squares += value * value;
    if (value >= SoundThreshold)
    {
        firstSound = firstSound < 0 ? i : firstSound;
        lastSound = i;
    }
}

// 正弦波が続く録音のための周波数。最後の1秒で、負から正へ変わる回数を数える。
int from = Math.Max(1, samples.Count - SampleRate);
int crossings = 0;
for (int i = from; i < samples.Count; i++)
    if (samples[i - 1] < 0 && samples[i] >= 0)
        crossings++;

return Report(new
{
    result = error is null ? "ok" : "error",
    error,
    startedUtc = startedUtc.ToString("O", CultureInfo.InvariantCulture),
    frames = samples.Count,
    maxAbs,
    rmsDbfs = squares > 0 ? Math.Round(10 * Math.Log10(squares / samples.Count), 1) : (double?)null,
    firstSoundMs = firstSound < 0 ? (int?)null : firstSound / (SampleRate / 1000),
    lastSoundMs = lastSound < 0 ? (int?)null : lastSound / (SampleRate / 1000),
    lastSecondHz = crossings
}, error is null ? 0 : 1);

static string? Check(string name, uint code) => code == 0 ? null : $"{name} {code}";

static int Report(object value, int exitCode)
{
    Console.WriteLine(JsonSerializer.Serialize(value));
    return exitCode;
}

static bool TryGetDeviceNames(out List<string> names, out string? error)
{
    names = new List<string>();
    error = null;
    try
    {
        uint count = Native.waveInGetNumDevs();
        for (uint i = 0; i < count; i++)
        {
            uint result = Native.waveInGetDevCaps(i, out WaveInCaps caps, (uint)Marshal.SizeOf<WaveInCaps>());
            if (result != 0)
            {
                error = $"waveInGetDevCaps {result}";
                return false;
            }
            names.Add(caps.Name);
        }
        return true;
    }
    catch (Exception ex)
    {
        error = ex.Message;
        return false;
    }
}

static void WriteWave(string path, List<float> samples)
{
    using var writer = new BinaryWriter(File.Create(path), Encoding.ASCII);
    int size = samples.Count * 2;
    writer.Write("RIFF"u8);
    writer.Write(36 + size);
    writer.Write("WAVEfmt "u8);
    writer.Write(16);
    writer.Write((ushort)1);
    writer.Write((ushort)1);
    writer.Write(SampleRate);
    writer.Write(SampleRate * 2);
    writer.Write((ushort)2);
    writer.Write((ushort)16);
    writer.Write("data"u8);
    writer.Write(size);
    foreach (float sample in samples)
        writer.Write((short)Math.Clamp(MathF.Round(sample * 32768), short.MinValue, short.MaxValue));
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct WaveFormat
{
    public ushort FormatTag;
    public ushort Channels;
    public uint SamplesPerSec;
    public uint AvgBytesPerSec;
    public ushort BlockAlign;
    public ushort BitsPerSample;
    public ushort ExtraSize;
}

[StructLayout(LayoutKind.Sequential)]
internal struct WaveHeader
{
    public nint Data;
    public uint BufferLength;
    public uint BytesRecorded;
    public nint User;
    public uint Flags;
    public uint Loops;
    public nint Next;
    public nint Reserved;
}

[StructLayout(LayoutKind.Sequential, Pack = 1, CharSet = CharSet.Unicode)]
internal struct WaveInCaps
{
    public ushort ManufacturerId;
    public ushort ProductId;
    public uint DriverVersion;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
    public string Name;
    public uint Formats;
    public ushort Channels;
    public ushort Reserved;
}

internal static class Native
{
    [DllImport("winmm.dll")] public static extern uint waveInGetNumDevs();
    [DllImport("winmm.dll", EntryPoint = "waveInGetDevCapsW", CharSet = CharSet.Unicode)]
    public static extern uint waveInGetDevCaps(nuint device, out WaveInCaps caps, uint size);
    [DllImport("winmm.dll")]
    public static extern uint waveInOpen(out nint handle, uint device, in WaveFormat format, nint callback, nint instance, uint flags);
    [DllImport("winmm.dll")] public static extern uint waveInPrepareHeader(nint handle, nint header, uint size);
    [DllImport("winmm.dll")] public static extern uint waveInAddBuffer(nint handle, nint header, uint size);
    [DllImport("winmm.dll")] public static extern uint waveInStart(nint handle);
    [DllImport("winmm.dll")] public static extern uint waveInReset(nint handle);
    [DllImport("winmm.dll")] public static extern uint waveInUnprepareHeader(nint handle, nint header, uint size);
    [DllImport("winmm.dll")] public static extern uint waveInClose(nint handle);
}
