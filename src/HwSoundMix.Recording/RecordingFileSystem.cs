using System.Runtime.InteropServices;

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
    /// <summary>
    /// 新しいフォルダを作る。同名のフォルダかファイルがあればfalse。親フォルダがなければ例外とし、親は作らない。
    /// 確認と作成は分けられないこと。同時に呼ばれても、trueを返すのは1回だけ。
    /// </summary>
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
        // Directory.CreateDirectoryは既存でも成功し、なくなった親（外れたドライブなど）も作り直す。
        // OSの作成処理を直接呼ぶと、ほかのプロセスとの間でも1つだけが成功し、親は作られない。
        string fullPath = Path.GetFullPath(path);
        bool windows = OperatingSystem.IsWindows();
        if (windows ? CreateDirectoryW(ToLongPath(fullPath), 0) : MakeDirectory(fullPath, UnixMode) == 0)
            return true;

        int error = Marshal.GetLastPInvokeError();
        if (error == (windows ? WindowsAlreadyExists : UnixAlreadyExists))
            return false;
        throw new IOException("The session folder could not be created.",
            windows ? unchecked((int)0x80070000) | error : error);
    }

    public IRecordingFile CreateFile(string path) =>
        new RealFile(File.OpenHandle(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read));

    public void MoveFile(string sourcePath, string destinationPath) =>
        File.Move(sourcePath, destinationPath, overwrite: false);

    private const int WindowsAlreadyExists = 183; // ERROR_ALREADY_EXISTS
    private const int UnixAlreadyExists = 17;     // EEXIST。LinuxとmacOSで同じ
    private const uint UnixMode = 0b111_111_111;  // 0777。実際の権限はumaskで決まり、.NETの既定と同じ

    // .NETのファイル操作と同じく、260文字を超えるパスも扱えるようにする。
    private static string ToLongPath(string fullPath) =>
        fullPath.StartsWith(@"\\?\", StringComparison.Ordinal) || fullPath.StartsWith(@"\\.\", StringComparison.Ordinal)
            ? fullPath
            : fullPath.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + fullPath[2..] : @"\\?\" + fullPath;

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, nint securityAttributes);

    [DllImport("libc", EntryPoint = "mkdir", ExactSpelling = true, SetLastError = true)]
    private static extern int MakeDirectory([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    private sealed class RealFile(Microsoft.Win32.SafeHandles.SafeFileHandle handle) : IRecordingFile
    {
        public void WriteAt(long offset, ReadOnlySpan<byte> data) => RandomAccess.Write(handle, data, offset);
        public void FlushToDisk() => RandomAccess.FlushToDisk(handle);
        public void Dispose() => handle.Dispose();
    }
}
