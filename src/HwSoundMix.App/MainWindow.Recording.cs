using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HwSoundMix.App.Core;
using HwSoundMix.App.Theme;
using HwSoundMix.Capture;

namespace HwSoundMix.App;

public partial class MainWindow
{
    internal const string DoubleRecordingAdvisory =
        "OBS 等でデスクトップ音声や元アプリの音声を同時録音していると音が二重になります。ミキサーの録音ファイルを使う場合は、録画側のデスクトップ音声トラックを分けるかミュートしてください。";

    internal const string RecordingFolderPickErrorNotice =
        "録音の保存先を選べませんでした。保存先は変更していません。もう一度お試しください。";

    private const string RecordingFailedNoticePrefix = "録音を続けられませんでした";

    private enum RecordToggleAction { None, Start, Stop }

    private readonly IFolderPicker? folderPicker;
    private TextBlock? overlayRecordingFolderText;
    private TextBlock? overlayRecordingFolderHint;
    private Button? overlayPickRecordingFolderButton;
    private Button? overlayClearRecordingFolderButton;
    private string? lastRecordToggleLabel;
    private bool restoreRecordToggleFocus;
    private RecordToggleAction? pressedRecordAction; // 押した時点で表示していた操作。押していなければnull
    private bool recordingFolderSavePending;
    private bool recordingFolderPickFailed;
    private long? announcedRecordingFailureVersion;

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
    private void UpdateRecordingHeader(AppSnapshot snap, bool overlayBlocking)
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
        // 重ねた画面の後ろでは、録音の開始も停止も受け付けない。
        bool enabled = !overlayBlocking && (snap.IsRecording
            ? snap.CanStopRecording
            : !snap.IsStoppingRecording && snap.CanStartRecording);
        // 無効にするとキーボードの位置を失うため、再び押せるようになったら戻す。
        // 重ねた画面を閉じた後の位置は、その画面の決まりに任せる。
        if (overlayBlocking)
            restoreRecordToggleFocus = false;
        else if (!enabled && RecordToggleButton.IsKeyboardFocused)
            restoreRecordToggleFocus = true;
        RecordToggleButton.IsEnabled = enabled;

        string label = snap.IsRecording ? "録音を停止" : snap.IsStoppingRecording ? "録音停止中" : "録音を開始";
        if (lastRecordToggleLabel != label)
        {
            lastRecordToggleLabel = label;
            SetIconButtonContent(RecordToggleButton, busy ? Icons.StopSquare : Icons.RecordDot, label, filled: true);
            AutomationProperties.SetName(RecordToggleButton, label);
        }

        string description = BuildRecordToggleDescription(snap, overlayBlocking);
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

    private string BuildRecordToggleDescription(AppSnapshot snap, bool overlayBlocking)
    {
        if (snap.IsRecording)
            return overlayBlocking
                ? "録音だけを止めるには、開いている画面を閉じてください。"
                : "録音だけを止めます。ほかの出力設定は変更しません。";
        if (snap.IsStoppingRecording)
            return "録音を止め、ファイルを仕上げています。";
        if (snap.CanStartRecording && overlayBlocking)
            return "録音を始めるには、開いている画面を閉じてください。";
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
        // 押した人が見ていた操作だけを行う。裏で録音が終わっていても、逆の操作に読み替えない。
        // 読み上げソフトなどからの操作には押下がないため、いまの表示だけで決める。
        RecordToggleAction shown = ShownRecordAction(lastSnapshot);
        bool unchanged = pressedRecordAction is null || pressedRecordAction == shown;
        pressedRecordAction = null;

        AppSnapshot now = controller.GetSnapshot();
        if (unchanged && !now.Overlay.IsOpen && !isSaveAsOverlayOpen)
        {
            if (shown == RecordToggleAction.Stop && now.CanStopRecording)
                controller.StopRecording();
            else if (shown == RecordToggleAction.Start && now.CanStartRecording)
                controller.StartRecording();
        }
        ApplySnapshot(controller.GetSnapshot());
    }

    private static RecordToggleAction ShownRecordAction(AppSnapshot? shown) => shown switch
    {
        null or { IsStoppingRecording: true } => RecordToggleAction.None,
        { IsRecording: true } => RecordToggleAction.Stop,
        _ => RecordToggleAction.Start
    };

    // マウスとSpaceは離したときにClickになる。その間に表示が変わり得るため、押した時点の操作を覚える。
    private void TrackRecordTogglePress()
    {
        Button button = RecordToggleButton;
        button.PreviewMouseLeftButtonDown += (_, e) =>
        {
            // タッチやペンでは、離したときにマウスの押下が届くことがある。触れた時点の操作を残す。
            if (e.StylusDevice is null || pressedRecordAction is null)
                RememberIfNewPress();
        };
        button.PreviewStylusDown += (_, _) => RememberIfNewPress();
        button.PreviewKeyDown += (_, e) =>
        {
            if (e.IsRepeat)
                return;
            if (e.Key == Key.Enter)
                pressedRecordAction = ShownRecordAction(lastSnapshot); // Enterは、その場でClickになる
            else if (e.Key == Key.Space)
                RememberIfNewPress();
            else
                ForgetWhenReleased();
        };
        button.PreviewMouseLeftButtonUp += (_, _) => ForgetWhenReleased();
        button.PreviewStylusUp += (_, _) => ForgetWhenReleased();
        button.PreviewKeyUp += (_, _) => ForgetWhenReleased();
        button.LostMouseCapture += (_, _) => ForgetWhenReleased();
        button.LostKeyboardFocus += (_, _) => ForgetWhenReleased();

        // マウスとSpaceを重ねて押したときは、先に押したほうの操作を残す。
        bool IsHeld() => button.IsPressed || button.IsMouseCaptured;
        void RememberIfNewPress()
        {
            // 捕捉を失ったままSpaceを離すと、IsPressedだけが残ることがある。未記録なら必ず覚える。
            if (pressedRecordAction is null || !IsHeld())
                pressedRecordAction = ShownRecordAction(lastSnapshot);
        }

        // ボタンは、マウスの捕捉を放してからClickを起こす。ここですぐ消すと、Clickで照合できない。
        void ForgetWhenReleased() => Dispatcher.BeginInvoke(() =>
        {
            if (!IsHeld())
                pressedRecordAction = null;
        }, DispatcherPriority.Normal);
    }

    private static bool IsRecordingFailureNotice(AppSnapshot snap) =>
        snap.Notice?.StartsWith(RecordingFailedNoticePrefix, StringComparison.Ordinal) == true;

    /// <summary>同じ失敗の案内は、続いている出力の文言が変わっても一度だけ読む。</summary>
    private bool ShouldAnnounceNotice(AppSnapshot snap)
    {
        if (!IsRecordingFailureNotice(snap))
            return true;
        if (announcedRecordingFailureVersion == snap.NoticeVersion)
            return false;
        announcedRecordingFailureVersion = snap.NoticeVersion;
        return true;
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
        bool failed = snap.NoticeVersion != prev.NoticeVersion && IsRecordingFailureNotice(snap);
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

        overlayRecordingFolderHint = AddText(string.Empty, "FontSmall", "WarnBrush", 4);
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
        if (!snap.Overlay.IsOpen)
            recordingFolderPickFailed = false;
        if (overlayRecordingFolderText is null || overlayRecordingFolderHint is null ||
            overlayPickRecordingFolderButton is null || overlayClearRecordingFolderButton is null)
            return;

        string folder = string.IsNullOrEmpty(snap.RecordingDirectory)
            ? "未設定（保存先を選ぶと録音できます）"
            : isDemoMode ? "見本用の一時フォルダ（アプリを閉じると消えます）" : snap.RecordingDirectory;
        overlayRecordingFolderText.Text = folder;
        AutomationProperties.SetName(overlayRecordingFolderText, $"録音の保存先：{folder}");

        bool canChange = CanChangeRecordingFolder(snap);
        overlayRecordingFolderHint.Text = canChange ? RecordingFolderPickErrorNotice : "保存先の変更は停止中に行えます。";
        overlayRecordingFolderHint.Visibility = canChange && !recordingFolderPickFailed ? Visibility.Collapsed : Visibility.Visible;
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
        string? selected = null;
        recordingFolderPickFailed = false;
        try
        {
            selected = folderPicker?.PickFolder(this, before.RecordingDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or
            COMException or Win32Exception or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            // 例外の文にはパスが入り得るため、表示しない。
            recordingFolderPickFailed = true;
        }

        // 選択中も画面の更新は進み、Windowsの終了などで閉じられることがある。
        if (closed)
            return;
        if (selected is not null)
        {
            ChangeRecordingFolder(selected);
            return;
        }
        ApplySnapshot(controller.GetSnapshot());
        if (recordingFolderPickFailed)
            RaiseLiveAnnouncement(RecordingFolderPickErrorNotice, assertive: false);
    }

    private void ChangeRecordingFolder(string? folder)
    {
        if (!CanChangeRecordingFolder(controller.GetSnapshot()))
            return;
        recordingFolderPickFailed = false;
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
