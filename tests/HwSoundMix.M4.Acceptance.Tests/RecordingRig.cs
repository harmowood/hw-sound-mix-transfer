using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;
using HwSoundMix.Recording;

namespace HwSoundMix.M4.Acceptance.Tests;

// Closeは実際に閉じた後、BeforeCloseは閉じる前。
internal enum FileStep { Write, Flush, BeforeClose, Close }

/// <summary>実際のファイル操作の直前に処理を挟み、遅延や例外を起こす。</summary>
internal sealed class FaultFiles : IRecordingFileSystem
{
    private int open;
    private readonly ConcurrentQueue<IDisposable> leaked = new();
    public volatile Action<FileStep, string>? Before;
    public int StillOpen => Volatile.Read(ref open);

    /// <summary>閉じる前の例外で開いたまま残ったファイルを、後始末で閉じる。</summary>
    public void CloseLeaked()
    {
        while (leaked.TryDequeue(out IDisposable? file))
        {
            file.Dispose();
            Interlocked.Decrement(ref open);
        }
    }

    public bool TryCreateDirectory(string path) => RealRecordingFileSystem.Instance.TryCreateDirectory(path);
    public void MoveFile(string sourcePath, string destinationPath) =>
        RealRecordingFileSystem.Instance.MoveFile(sourcePath, destinationPath);

    public IRecordingFile CreateFile(string path)
    {
        IRecordingFile file = RealRecordingFileSystem.Instance.CreateFile(path);
        Interlocked.Increment(ref open);
        return new FaultFile(this, file, Path.GetFileName(path));
    }

    private sealed class FaultFile(FaultFiles owner, IRecordingFile inner, string name) : IRecordingFile
    {
        public void WriteAt(long offset, ReadOnlySpan<byte> data)
        {
            if (offset > 0) owner.Before?.Invoke(FileStep.Write, name);
            inner.WriteAt(offset, data);
        }

        public void FlushToDisk()
        {
            owner.Before?.Invoke(FileStep.Flush, name);
            inner.FlushToDisk();
        }

        public void Dispose()
        {
            try
            {
                owner.Before?.Invoke(FileStep.BeforeClose, name);
            }
            catch
            {
                owner.leaked.Enqueue(inner);
                throw;
            }
            inner.Dispose();
            Interlocked.Decrement(ref owner.open);
            owner.Before?.Invoke(FileStep.Close, name);
        }
    }
}

/// <summary>6音源×6出力の仮環境に、一時フォルダへの録音を足す。</summary>
internal sealed class RecordingRig : IDisposable
{
    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2027, 1, 2, 3, 4, 5, TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    // 利用者名に見立てた架空の名前。保存先のパスに含め、ログや通知に出ないことを確かめる。
    public const string FictionalUser = "FictionalUser7d3f";
    public const string FailedNotice = "録音を続けられませんでした（未完ファイルが残っている可能性があります）";
    public const int TimeoutCode = unchecked((int)0x800705B4);

    public static readonly string[] WavNames =
        ["00_master.wav", "01_mic_Mic 1.wav", .. Enumerable.Range(1, FiveAppsRig.AppCount).Select(i => $"{i + 1:D2}_app_voice{i}.exe.wav")];

    private readonly string root = Directory.CreateTempSubdirectory("hwsm-m4-recording-").FullName;
    private bool closed;
    public readonly string Parent;
    public readonly FiveAppsRig Rig;
    public readonly FaultFiles Files = new();
    public readonly ConcurrentQueue<LiveRecordingHandle> Handles = new();
    public Action<LiveRecordingHandle>? OnCreated;

    public RecordingRig(int capacity = 512)
    {
        Parent = Directory.CreateDirectory(Path.Combine(root, FictionalUser)).FullName;
        Rig = new FiveAppsRig(diagnostics: new DiagnosticLog(Path.Combine(root, "logs")));
        Ui.RecordingFileSystem = Files;
        Ui.RecordingClock = new FixedClock();
        Ui.RecordingCapacityBlocks = capacity;
        Ui.OnRecordingHandleCreated = handle =>
        {
            Handles.Enqueue(handle);
            OnCreated?.Invoke(handle);
        };
        Ui.SetRecordingDirectory(Parent);
        Rig.Table();
        for (int s = 0; s < Signals.Tones.Length; s++) Rig.Waves[FiveAppsRig.SourceIds[s]] = Signals.Tones[s];
    }

    public AppController Ui => Rig.Ui;
    public AppSnapshot S => Rig.S;
    public LiveRecordingHandle Last => Handles.Last();

    /// <summary>送信を始めて数ブロック進め、録音を始める。</summary>
    public void StartSendingAndRecording(int before = 10)
    {
        Rig.Start();
        Rig.Pump(before);
        Record();
    }

    public void Record()
    {
        int handles = Handles.Count;
        Ui.StartRecording();
        Assert.AreEqual(handles + 1, Handles.Count, S.Notice);
    }

    public static void WaitFor(Func<bool> condition, string what) =>
        Assert.IsTrue(SpinWait.SpinUntil(condition, FiveAppsRig.Watchdog), $"{what}を確認できません");

    public void AwaitRecordingEnded() =>
        WaitFor(() => S is { IsRecording: false, IsStoppingRecording: false }, "録音の終了");

    public string[] FileNames(LiveRecordingHandle handle) =>
        [.. Directory.GetFiles(handle.SessionDirectory!).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal)];

    /// <summary>完了を確かめ、全体、音源別の順にサンプルを返す。</summary>
    public short[][] ReadComplete(LiveRecordingHandle handle, int blocks, int skipped = 0)
    {
        string directory = handle.SessionDirectory!;
        CollectionAssert.AreEqual(WavNames.Append("session.complete.json").ToArray(), FileNames(handle));
        Assert.IsTrue(RecordingSessionInspector.IsCompleteSession(directory));
        Assert.AreEqual(0, Files.StillOpen);
        using JsonDocument marker = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, "session.complete.json")));
        Assert.AreEqual(blocks, marker.RootElement.GetProperty("totalBlocks").GetInt64());
        Assert.AreEqual(skipped, marker.RootElement.GetProperty("skippedBlocks").GetInt64());
        short[][] files = [.. WavNames.Select(name => ReadWav(Path.Combine(directory, name)))];
        foreach (short[] samples in files)
            Assert.HasCount(blocks * MixFormat.BlockFrames, samples);
        return files;
    }

    public void AssertIncomplete(LiveRecordingHandle handle)
    {
        Assert.AreEqual(0, Files.StillOpen, "開いたままのファイル");
        CollectionAssert.AreEqual(WavNames.Select(n => n + ".part").ToArray(), FileNames(handle));
        Assert.IsFalse(RecordingSessionInspector.IsCompleteSession(handle.SessionDirectory!));
    }

    private static short[] ReadWav(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        Assert.AreEqual((uint)(bytes.Length - 44), BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(40)));
        return MemoryMarshal.Cast<byte, short>(bytes.AsSpan(44)).ToArray();
    }

    /// <summary>送信、自分の耳とも、開始から現在まで1サンプルも途切れていない。</summary>
    public void AssertSendingUninterrupted()
    {
        Assert.AreEqual(AppMode.Sending, S.Mode, S.ErrorMessage);
        Assert.IsTrue(S.Destinations.All(d => d.RuntimeState == CaptureState.Running));
        Assert.IsTrue(Rig.Ports.All(p => p.Stops == 0));
        for (int o = 0; o < FiveAppsRig.OutputIds.Length; o++) Signals.AssertContinuous(Rig, o);
    }

    /// <summary>アプリを閉じて診断ログを読み、固定の語と数だけであることを確かめる。</summary>
    public string[] CloseAndReadRecordingLog()
    {
        Close();
        string path = Path.Combine(root, "logs", "diagnostics.log");
        string text = File.Exists(path) ? File.ReadAllText(path) : "";
        foreach (string secret in new[] { FictionalUser, "voice", "Mic 1", ".wav", "20270102" })
            Assert.DoesNotContain(secret, text);
        // 先頭の時刻を除く。
        return [.. text.Split('\n').Where(l => l.Contains("|Recording|")).Select(l => l[(l.IndexOf('|') + 1)..])];
    }

    private void Close()
    {
        if (closed) return;
        closed = true;
        Files.Before = null;
        Rig.Dispose();
    }

    public void Dispose()
    {
        Close();
        Files.CloseLeaked();
        WaitFor(() => Files.StillOpen == 0, "ファイルのクローズ");
        Directory.Delete(root, recursive: true);
    }
}
