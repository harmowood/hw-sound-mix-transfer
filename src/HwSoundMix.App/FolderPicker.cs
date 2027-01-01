using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace HwSoundMix.App;

internal interface IFolderPicker
{
    /// <summary>選ばれたフォルダの絶対パス。取り消されたらnull。</summary>
    string? PickFolder(Window owner, string? initialDirectory);
}

internal sealed class WindowsFolderPicker : IFolderPicker
{
    public static WindowsFolderPicker Instance { get; } = new();

    public string? PickFolder(Window owner, string? initialDirectory)
    {
        var dialog = new OpenFolderDialog { Title = "録音の保存先を選ぶ" };
        // 外れたドライブや切れた共有フォルダを渡すと、例外になることがある。
        if (Directory.Exists(initialDirectory))
            dialog.InitialDirectory = initialDirectory;
        return dialog.ShowDialog(owner) == true ? dialog.FolderName : null;
    }
}
