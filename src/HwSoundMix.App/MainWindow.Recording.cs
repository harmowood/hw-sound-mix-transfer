using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HwSoundMix.App.Core;
using HwSoundMix.App.Theme;
using HwSoundMix.Capture;

namespace HwSoundMix.App;

public partial class MainWindow
{
    internal const string DoubleRecordingAdvisory =
        "OBS 等でデスクトップ音声や元アプリの音声を同時録音していると音が二重になります。ミキサーの録音ファイルを使う場合は、録画側のデスクトップ音声トラックを分けるかミュートしてください。";

    private readonly IFolderPicker? folderPicker;
    private TextBlock? overlayRecordingFolderText;
    private TextBlock? overlayRecordingFolderHint;
    private Button? overlayPickRecordingFolderButton;
    private Button? overlayClearRecordingFolderButton;
    private string? lastRecordToggleLabel;
    private bool restoreRecordToggleFocus;
    private bool recordingFolderSavePending;

    internal Button RecordToggleButtonForTests => RecordToggleButton;
    internal Border RecordingStatusBadgeForTests => RecordingStatusBadge;
    internal TextBlock RecordingStatusTextForTests => RecordingStatusText;
    internal TextBlock? OverlayRecordingFolderTextForTests => overlayRecordingFolderText;
    internal TextBlock? OverlayRecordingFolderHintForTests => overlayRecordingFolderHint;
    internal Button? OverlayPickRecordingFolderButtonForTests => overlayPickRecordingFolderButton;
    internal Button? OverlayClearRecordingFolderButtonForTests => overlayClearRecordingFolderButton;
    internal StackPanel OverlayBodyPanelForTests => OverlayBodyPanel;

    private static bool CanChangeRecordingFolder(AppSnapshot snap) =>
        snap.Mode == AppMode.Stopped && !snap.IsStopping && !snap.IsRecording && !snap.IsStoppingRecording;

    // --- ヘッダー ---
    private void UpdateRecordingHeader(AppSnapshot snap)
    {
        bool busy = snap.IsRecording || snap.IsStoppingRecording;
        RecordingStatusBadge.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (busy)
        {
            string status = snap.IsRecording ? "録音中" : "録音停止中";
            if (RecordingStatusText.Text != status)
            {
                RecordingStatusText.Text = status;
                AutomationProperties.SetName(RecordingStatusBadge, status);
                RecordingStatusIconHost.Content = snap.IsRecording
                    ? Icons.CreateResourceBound(Icons.RecordDot, "MuteBrush", "IconSizeMedium", filled: true)
                    : Icons.CreateResourceBound(Icons.StopSquare, "SubBrush", "IconSizeMedium");
            }
        }

        bool visible = busy || snap.Mode is AppMode.Checking or AppMode.Sending;
        RecordToggleButton.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        bool enabled = snap.IsRecording
            ? snap.CanStopRecording
            : !snap.IsStoppingRecording && snap.CanStartRecording;
        // 無効にするとキーボードの位置を失うため、再び押せるようになったら戻す。
        if (!enabled && RecordToggleButton.IsKeyboardFocused)
            restoreRecordToggleFocus = true;
        RecordToggleButton.IsEnabled = enabled;

        string label = snap.IsRecording ? "録音を停止" : snap.IsStoppingRecording ? "録音停止中" : "録音を開始";
        if (lastRecordToggleLabel != label)
        {
            lastRecordToggleLabel = label;
            SetIconButtonContent(RecordToggleButton, busy ? Icons.StopSquare : Icons.RecordDot, label, filled: true);
            AutomationProperties.SetName(RecordToggleButton, label);
        }

        string description = BuildRecordToggleDescription(snap);
        RecordToggleButton.ToolTip = description;
        AutomationProperties.SetHelpText(RecordToggleButton, description);

        if (restoreRecordToggleFocus && (!visible || enabled))
        {
            restoreRecordToggleFocus = false;
            // ほかへ移っていれば、そのままにする。
            if (visible && Keyboard.FocusedElement is null or MainWindow)
                RecordToggleButton.Focus();
        }
    }

    private string BuildRecordToggleDescription(AppSnapshot snap)
    {
        if (snap.IsRecording)
            return snap.Mode == AppMode.Sending
                ? "録音だけを止めます。送信とモニター出力は続きます。"
                : "録音だけを止めます。モニター出力は続きます。";
        if (snap.IsStoppingRecording)
            return "録音を止め、ファイルを仕上げています。";
        if (snap.CanStartRecording)
            return isDemoMode
                ? "見本の音を一時フォルダへ録音します。アプリを閉じると消えます。"
                : "取得中の全音源を、全体と音源別のWAVファイルに録音します。";
        // スリープの停止待ちでは全体が停止し、このボタンは出ない。
        if (powerBridge.IsShuttingDown)
            return "アプリを終了しているため、録音を始められません。";
        if (controller.IsPowerNotificationRegistrationFailed)
            return "スリープと復帰の通知を登録できていないため、録音を始められません。下の［再登録］を押してください。";
        if (string.IsNullOrEmpty(snap.RecordingDirectory))
            return "録音の保存先が未設定です。停止中に［設定］の「録音」でフォルダを選んでください。";
        if (snap.IsStarting || snap.IsStopping)
            return "開始や停止の処理が終わるまで、録音を始められません。";
        if (!snap.Sources.Any(s => s.RuntimeState is CaptureState.Starting or CaptureState.Running))
            return "取得中の音源がないため、録音を始められません。";
        return "前の録音の終了を確認できるまで、録音を始められません。解消しない場合は、アプリを開き直してください。";
    }

    private void OnRecordToggleClick(object sender, RoutedEventArgs e)
    {
        if (controller.GetSnapshot().IsRecording)
            controller.StopRecording();
        else
            controller.StartRecording();
        ApplySnapshot(controller.GetSnapshot());
    }

    private static string? RecordingAnnouncement(AppSnapshot snap, AppSnapshot prev)
    {
        if (snap.IsRecording)
            return prev.IsRecording ? null : "録音中";
        if (snap.IsStoppingRecording)
            return prev.IsStoppingRecording ? null : "録音停止中";
        if (!prev.IsRecording && !prev.IsStoppingRecording)
            return null;
        // 保存できなかった場合は、同時に届く通知だけを読む。
        bool failed = snap.NoticeVersion != prev.NoticeVersion &&
            snap.Notice?.Contains("録音を続けられませんでした", StringComparison.Ordinal) == true;
        return failed ? null : "録音を終了しました";
    }

    // --- 設定 ---
    private void AddRecordingSettingsSection()
    {
        var divider = new Border { Height = 1, Margin = new Thickness(20, 4, 20, 4) };
        divider.SetResourceReference(Border.BackgroundProperty, "EdgeBrush");
        OverlayBodyPanel.Children.Add(divider);

        var section = new StackPanel { Margin = new Thickness(20, 12, 20, 12) };
        TextBlock title = AddText("録音", "FontBody", "InkBrush", 0);
        title.FontWeight = FontWeights.SemiBold;
        AddText("保存先", "FontSmall", "SubBrush", 4);
        overlayRecordingFolderText = AddText(string.Empty, "FontBody", "InkBrush", 2);

        var buttons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        overlayPickRecordingFolderButton = AddButton("フォルダを選ぶ", PickRecordingFolder);
        overlayClearRecordingFolderButton = AddButton("保存先をクリア", () => ChangeRecordingFolder(null));
        section.Children.Add(buttons);

        overlayRecordingFolderHint = AddText("保存先の変更は停止中に行えます。", "FontSmall", "WarnBrush", 4);
        overlayRecordingFolderHint.FontWeight = FontWeights.SemiBold;
        AddText(DoubleRecordingAdvisory, "FontSmall", "SubBrush", 10);
        OverlayBodyPanel.Children.Add(section);

        TextBlock AddText(string text, string fontKey, string brushKey, double top)
        {
            var block = new TextBlock
            {
                Text = text,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, top, 0, 0)
            };
            block.SetResourceReference(TextBlock.FontSizeProperty, fontKey);
            block.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
            section.Children.Add(block);
            return block;
        }

        Button AddButton(string label, Action onClick)
        {
            var button = new Button { Content = label, Margin = new Thickness(0, 0, 8, 4) };
            button.SetResourceReference(StyleProperty, "HeaderButtonStyle");
            AutomationProperties.SetName(button, $"{label}（録音）");
            button.GotKeyboardFocus += (_, _) => button.BringIntoView();
            button.Click += (_, _) => onClick();
            buttons.Children.Add(button);
            return button;
        }
    }

    private void UpdateRecordingSettingsInPlace(AppSnapshot snap)
    {
        if (overlayRecordingFolderText is null || overlayRecordingFolderHint is null ||
            overlayPickRecordingFolderButton is null || overlayClearRecordingFolderButton is null)
            return;

        string folder = string.IsNullOrEmpty(snap.RecordingDirectory)
            ? "未設定（保存先を選ぶと録音できます）"
            : isDemoMode ? "見本用の一時フォルダ（アプリを閉じると消えます）" : snap.RecordingDirectory;
        overlayRecordingFolderText.Text = folder;
        AutomationProperties.SetName(overlayRecordingFolderText, $"録音の保存先：{folder}");

        bool canChange = CanChangeRecordingFolder(snap);
        overlayRecordingFolderHint.Visibility = canChange ? Visibility.Collapsed : Visibility.Visible;
        foreach (Button button in new[] { overlayPickRecordingFolderButton, overlayClearRecordingFolderButton })
        {
            button.IsEnabled = canChange;
            AutomationProperties.SetHelpText(button, canChange ? string.Empty : overlayRecordingFolderHint.Text);
        }
    }

    private void ForgetRecordingSettingsControls()
    {
        overlayRecordingFolderText = null;
        overlayRecordingFolderHint = null;
        overlayPickRecordingFolderButton = null;
        overlayClearRecordingFolderButton = null;
    }

    private void PickRecordingFolder()
    {
        AppSnapshot before = controller.GetSnapshot();
        if (!CanChangeRecordingFolder(before))
            return;
        // 選択中も画面の更新は進み、Windowsの終了などで閉じられることがある。
        if (folderPicker?.PickFolder(this, before.RecordingDirectory) is { } selected && !closed)
            ChangeRecordingFolder(selected);
    }

    private void ChangeRecordingFolder(string? folder)
    {
        if (!CanChangeRecordingFolder(controller.GetSnapshot()))
            return;
        controller.SetRecordingDirectory(folder);
        ApplySnapshot(controller.GetSnapshot());
        recordingFolderSavePending = true;
        SaveSettings();
    }

    // 表示モードと保存先は1つのファイルに入る。片方を変えたときも、必ず両方を書く。
    private void SaveSettings() =>
        latestThemeSaveGeneration = settingsSaveQueue.Enqueue(
            new AppSettingsData(currentThemePreference, controller.GetSnapshot().RecordingDirectory));
}
