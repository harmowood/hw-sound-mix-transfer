namespace HwSoundMix.Recording;

/// <summary>書き込み中のファイル1つ。書込スレッドだけが使う。</summary>
public interface IRecordingFile : IDisposable
{
    void WriteAt(long offset, ReadOnlySpan<byte> data);

    /// <summary>OSのキャッシュを含め、ディスクへ書き出す。</summary>
    void FlushToDisk();
}

/// <summary>録音が使うファイル操作。どの操作も、既存のファイルやフォルダを上書きしない。</summary>
public interface IRecordingFileSystem
{
    /// <summary>新しいフォルダを作る。同名のフォルダかファイルがあればfalse。親フォルダがなければ例外。</summary>
    bool TryCreateDirectory(string path);

    /// <summary>新しいファイルを開く。同名のファイルがあれば例外。</summary>
    IRecordingFile CreateFile(string path);

    /// <summary>名前を変える。移動先に同名のファイルがあれば例外。</summary>
    void MoveFile(string sourcePath, string destinationPath);
}

public sealed class RealRecordingFileSystem : IRecordingFileSystem
{
    public static RealRecordingFileSystem Instance { get; } = new();

    public bool TryCreateDirectory(string path)
    {
        // 親フォルダは利用者が選んだ場所。外れたドライブなどを、別の場所に作り直さない。
        if (!Directory.Exists(Path.GetDirectoryName(path)))
            throw new DirectoryNotFoundException("The parent recording folder does not exist.");
        if (Path.Exists(path))
            return false;
        Directory.CreateDirectory(path);
        return true;
    }

    public IRecordingFile CreateFile(string path) =>
        new RealFile(File.OpenHandle(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read));

    public void MoveFile(string sourcePath, string destinationPath) =>
        File.Move(sourcePath, destinationPath, overwrite: false);

    private sealed class RealFile(Microsoft.Win32.SafeHandles.SafeFileHandle handle) : IRecordingFile
    {
        public void WriteAt(long offset, ReadOnlySpan<byte> data) => RandomAccess.Write(handle, data, offset);
        public void FlushToDisk() => RandomAccess.FlushToDisk(handle);
        public void Dispose() => handle.Dispose();
    }
}
