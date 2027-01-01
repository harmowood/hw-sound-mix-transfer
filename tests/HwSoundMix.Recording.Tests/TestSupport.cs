global using HwSoundMix.Mixing;
global using HwSoundMix.Recording;
global using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace HwSoundMix.Recording.Tests;

internal sealed class FixedClock : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => new(2027, 1, 2, 3, 4, 5, TimeSpan.Zero);
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
}

internal sealed class TempFolder : IDisposable
{
    public string FullPath { get; } = Directory.CreateTempSubdirectory("hwsm-recording-").FullName;
    public void Dispose() => Directory.Delete(FullPath, recursive: true);
}

public enum FileOp { CreateDirectory, Create, Write, Flush, Close, Move }

/// <summary>実際のファイル操作の直前に処理を挟み、遅延や例外を起こす。開いたままのファイルも数える。</summary>
internal sealed class FaultFileSystem(Action<FileOp, string> before) : IRecordingFileSystem
{
    private readonly Action<FileOp, string> before = before;
    private readonly IRecordingFileSystem inner = RealRecordingFileSystem.Instance;
    private int opened, closed;

    public int Opened => Volatile.Read(ref opened);
    public int StillOpen => Opened - Volatile.Read(ref closed);

    public bool TryCreateDirectory(string path)
    {
        before(FileOp.CreateDirectory, Path.GetFileName(path));
        return inner.TryCreateDirectory(path);
    }

    public IRecordingFile CreateFile(string path)
    {
        before(FileOp.Create, Path.GetFileName(path));
        IRecordingFile file = inner.CreateFile(path);
        Interlocked.Increment(ref opened);
        return new FaultFile(this, file, Path.GetFileName(path));
    }

    public void MoveFile(string sourcePath, string destinationPath)
    {
        before(FileOp.Move, Path.GetFileName(destinationPath));
        inner.MoveFile(sourcePath, destinationPath);
    }

    private sealed class FaultFile(FaultFileSystem owner, IRecordingFile inner, string name) : IRecordingFile
    {
        public void WriteAt(long offset, ReadOnlySpan<byte> data)
        {
            if (offset > 0) owner.before(FileOp.Write, name); // ヘッダーは対象にしない
            inner.WriteAt(offset, data);
        }

        public void FlushToDisk()
        {
            owner.before(FileOp.Flush, name);
            inner.FlushToDisk();
        }

        public void Dispose()
        {
            inner.Dispose();
            Interlocked.Increment(ref owner.closed);
            owner.before(FileOp.Close, name);
        }
    }
}

/// <summary>メモリ上のファイル。同じ内容の書き込みは1つだけ保持するので、15分の周期音でも小さい。内容は失わない。</summary>
internal sealed class MemoryFileSystem : IRecordingFileSystem
{
    private readonly ConcurrentDictionary<string, MemoryFile> files = new();
    private readonly ConcurrentDictionary<string, bool> directories = new();

    public string[] Names => [.. files.Keys.Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal)];
    public MemoryFile this[string name] => files.Single(f => Path.GetFileName(f.Key) == name).Value;
    public bool TryCreateDirectory(string path) => directories.TryAdd(path, true);

    public IRecordingFile CreateFile(string path)
    {
        var file = new MemoryFile();
        return files.TryAdd(path, file) ? file : throw new IOException("exists");
    }

    public void MoveFile(string sourcePath, string destinationPath)
    {
        if (!files.TryGetValue(sourcePath, out MemoryFile? file) || !file.Closed)
            throw new IOException("missing or open");
        if (!files.TryAdd(destinationPath, file))
            throw new IOException("exists");
        files.TryRemove(sourcePath, out _);
    }
}

internal sealed class MemoryFile : IRecordingFile
{
    private readonly Dictionary<int, List<byte[]>> unique = [];
    private readonly List<byte[]> chunks = [];
    private byte[] first = [];
    private long length;

    public bool Closed { get; private set; }
    public bool Flushed { get; private set; }

    public void WriteAt(long offset, ReadOnlySpan<byte> data)
    {
        Assert.IsFalse(Closed);
        Flushed = false;
        if (offset == 0)
        {
            first = data.ToArray();
            length = Math.Max(length, data.Length);
            return;
        }

        Assert.AreEqual(length, offset); // ヘッダー以外は追記だけ
        length += data.Length;
        var hash = new HashCode();
        hash.AddBytes(data);
        int key = hash.ToHashCode();
        if (!unique.TryGetValue(key, out List<byte[]>? same))
            unique[key] = same = [];
        foreach (byte[] known in same)
        {
            if (data.SequenceEqual(known))
            {
                chunks.Add(known);
                return;
            }
        }
        same.Add(data.ToArray());
        chunks.Add(same[^1]);
    }

    public void FlushToDisk() => Flushed = true;
    public void Dispose() => Closed = true;

    public byte[] ToArray()
    {
        var all = new byte[length];
        first.CopyTo(all, 0);
        int at = first.Length;
        foreach (byte[] chunk in chunks)
        {
            chunk.CopyTo(all, at);
            at += chunk.Length;
        }
        Assert.AreEqual(length, at);
        return all;
    }
}

internal static class Wav
{
    public static short[] Read(string path) => Parse(File.ReadAllBytes(path));

    /// <summary>本体のコードを使わずにヘッダーの全項目を確かめ、サンプルを返す。</summary>
    public static short[] Parse(byte[] bytes)
    {
        ReadOnlySpan<byte> b = bytes;
        Assert.IsGreaterThanOrEqualTo(44, b.Length);
        Assert.IsTrue(b[..4].SequenceEqual("RIFF"u8));
        Assert.AreEqual((uint)(b.Length - 8), BinaryPrimitives.ReadUInt32LittleEndian(b[4..]), "RIFFサイズ");
        Assert.IsTrue(b[8..16].SequenceEqual("WAVEfmt "u8));
        Assert.AreEqual(16u, BinaryPrimitives.ReadUInt32LittleEndian(b[16..]));
        Assert.AreEqual((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(b[20..]), "PCM");
        Assert.AreEqual((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(b[22..]), "モノラル");
        Assert.AreEqual(48_000u, BinaryPrimitives.ReadUInt32LittleEndian(b[24..]));
        Assert.AreEqual(96_000u, BinaryPrimitives.ReadUInt32LittleEndian(b[28..]));
        Assert.AreEqual((ushort)2, BinaryPrimitives.ReadUInt16LittleEndian(b[32..]));
        Assert.AreEqual((ushort)16, BinaryPrimitives.ReadUInt16LittleEndian(b[34..]), "16ビット");
        Assert.IsTrue(b[36..40].SequenceEqual("data"u8));
        Assert.AreEqual((uint)(b.Length - 44), BinaryPrimitives.ReadUInt32LittleEndian(b[40..]), "dataサイズ");
        return MemoryMarshal.Cast<byte, short>(b[44..]).ToArray();
    }
}

internal static class Signals
{
    public const int Block = MixFormat.BlockFrames;

    public static float[] Tone(int hz, float amplitude, int frames) => Enumerable.Range(0, frames)
        .Select(n => (float)(amplitude * Math.Sin(2 * Math.PI * hz * n / MixFormat.SampleRate))).ToArray();

    /// <summary>1秒ちょうどの窓に含まれる、整数Hzの成分の大きさ（フルスケール比）。</summary>
    public static double Db(ReadOnlySpan<float> second, int hz)
    {
        Assert.AreEqual(MixFormat.SampleRate, second.Length);
        double re = 0, im = 0;
        for (int n = 0; n < second.Length; n++)
        {
            double angle = 2 * Math.PI * hz * n / MixFormat.SampleRate;
            re += second[n] * Math.Cos(angle);
            im += second[n] * Math.Sin(angle);
        }
        return 20 * Math.Log10(Math.Max(2 * Math.Sqrt(re * re + im * im) / second.Length, 1e-15));
    }

    public static float[] ToFloat(short[] samples) => [.. samples.Select(s => s / 32_767f)];

    public static short[] ToInt16(float[] samples)
    {
        var result = new short[samples.Length];
        SampleConverter.ToInt16(samples, result);
        return result;
    }

    /// <summary>各音源の同じ位置の1ブロックを、録音へ渡す並びにする。</summary>
    public static float[] Pack(float[][] sources, int block) =>
        [.. sources.SelectMany(s => s.AsSpan(block * Block, Block).ToArray())];
}

/// <summary>割り当てなしで確かめられる期限。退行したテストを無期限に待たせない。</summary>
internal readonly struct Deadline()
{
    private readonly long started = Stopwatch.GetTimestamp();
    public bool Expired => Stopwatch.GetElapsedTime(started) > Sessions.Watchdog;
}

internal static class Sessions
{
    public static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(30);

    public static RecordingTrackSpec[] ThreeTracks =>
    [
        new(RecordingTrackKind.Microphone, "Mic"),
        new(RecordingTrackKind.App, "AppA"),
        new(RecordingTrackKind.App, "AppB")
    ];

    public static readonly string[] ThreeTrackFiles =
        ["00_master.wav", "01_mic_Mic.wav", "02_app_AppA.wav", "03_app_AppB.wav"];

    public static RecordingSessionCore Start(string parent, IRecordingFileSystem? files = null,
        Action<RecordingFailureKind>? onStop = null, int capacity = 512, RecordingTrackSpec[]? tracks = null,
        long maxBlocks = WavFormat.MaxBlocks) =>
        RecordingSessionCore.Start(new RecordingSessionOptions
        {
            ParentDirectory = parent,
            Tracks = tracks ?? ThreeTracks,
            OnStopRequested = onStop,
            CapacityBlocks = capacity,
            FileSystem = files ?? RealRecordingFileSystem.Instance,
            Clock = new FixedClock(),
            MaxBlocks = maxBlocks
        });

    public static void WaitFor(Func<bool> condition, string what) =>
        Assert.IsTrue(SpinWait.SpinUntil(condition, Watchdog), $"{what}を確認できません");

    public static string[] FileNames(string directory) =>
        [.. Directory.GetFiles(directory).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal)];
}
