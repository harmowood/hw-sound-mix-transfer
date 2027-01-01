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

    private readonly IFolderPicker? folderPicker;
    private TextBlock? overlayRecordingFolderText;
    private TextBlock? overlayRecordingFolderHint;
    private Button? overlayPickRecordingFolderButton;
    private Button? overlayClearRecordingFolderButton;
    private string? lastStopRecordLabel;
    private Button? lostRecordFocus; // 選択中に押せなくなった録音ボタン。移る先が決まるまで覚える
    private bool recordingFolderSavePending;
    private bool recordingFolderPickFailed;
    private long? announcedRecordingFailureVersion;

    internal Button StartRecordButtonForTests => StartRecordButton;
    internal Button StopRecordButtonForTests => StopRecordButton;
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

        // 開始と停止は別のボタンにする。操作の途中で表示が変わっても、逆の操作にはならない。
        bool startWasFocused = StartRecordButton.IsFocused, stopWasFocused = StopRecordButton.IsFocused;
        StartRecordButton.Visibility = !busy && snap.Mode is AppMode.Checking or AppMode.Sending ? Visibility.Visible : Visibility.Collapsed;
        StopRecordButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        // 重ねた画面の後ろでは、録音の開始も停止も受け付けない。
        StartRecordButton.IsEnabled = !overlayBlocking && snap.CanStartRecording;
        StopRecordButton.IsEnabled = !overlayBlocking && snap.IsRecording && snap.CanStopRecording;

        string stopLabel = snap.IsStoppingRecording ? "録音停止中" : "録音を停止";
        if (lastStopRecordLabel != stopLabel)
        {
            lastStopRecordLabel = stopLabel;
            SetIconButtonContent(StopRecordButton, Icons.StopSquare, stopLabel, filled: true);
            AutomationProperties.SetName(StopRecordButton, stopLabel);
        }

        SetDescription(StartRecordButton, BuildStartRecordDescription(snap, overlayBlocking));
        SetDescription(StopRecordButton, BuildStopRecordDescription(snap, overlayBlocking));

        if (startWasFocused && !IsUsable(StartRecordButton))
            lostRecordFocus = StartRecordButton;
        else if (stopWasFocused && !IsUsable(StopRecordButton))
            lostRecordFocus = StopRecordButton;
        // 重ねた画面を閉じた後の位置は、その画面の決まりに任せる。
        if (overlayBlocking || snap.Mode == AppMode.Error)
            lostRecordFocus = null;
        RestoreRecordFocus(snap);

        static void SetDescription(Button button, string description)
        {
            button.ToolTip = description;
            AutomationProperties.SetHelpText(button, description);
        }
    }

    private static bool IsUsable(Button button) => button.Visibility == Visibility.Visible && button.IsEnabled;

    // 押せなくなったボタンからは、もう一方の録音ボタンへ移る。なければ停止ボタンへ移る。
    private void RestoreRecordFocus(AppSnapshot snap)
    {
        if (lostRecordFocus is null)
            return;
        Button? target =
            IsUsable(StartRecordButton) ? StartRecordButton :
            IsUsable(StopRecordButton) ? StopRecordButton : null;
        if (target is null)
        {
            // 録音の仕上げ中や、開始できない理由の表示中は待つ。すぐ［送信を停止］へ移すと、続けて押したキーで送信が止まる。
            if (snap.IsStoppingRecording ||
                (lostRecordFocus == StartRecordButton && StartRecordButton.Visibility == Visibility.Visible))
                return;
            target = IsUsable(StopSendButton) ? StopSendButton : IsUsable(StopAllButton) ? StopAllButton : null;
        }

        lostRecordFocus = null;
        // ほかへ移っていれば、そのままにする。隠した直後は、まだ元のボタンが選択中のことがある。
        IInputElement? focused = Keyboard.FocusedElement;
        if (focused is null or MainWindow || focused == StartRecordButton || focused == StopRecordButton)
            target?.Focus();
    }

    private static string BuildStopRecordDescription(AppSnapshot snap, bool overlayBlocking) =>
        snap.IsStoppingRecording ? "録音を止め、ファイルを仕上げています。"
        : overlayBlocking ? "録音だけを止めるには、開いている画面を閉じてください。"
        : "録音だけを止めます。ほかの出力設定は変更しません。";

    private string BuildStartRecordDescription(AppSnapshot snap, bool overlayBlocking)
    {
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

    private sealed record StylusContact(Button? RecordButton);

    // 画面に触れている指とペンが、どちらの録音ボタンから始まったか。
    private readonly Dictionary<int, StylusContact> stylusContacts = [];

    // 指とペンの操作は、後からマウスの操作として届く。その間に録音ボタンが入れ替わっていたら、押したことにしない。
    private void InitializeRecordTouchGuard()
    {
        // 無効なボタンに触れた場合はボタンへ届かないので、まず画面全体で「録音ボタン以外」と記録する。
        AddHandler(PreviewStylusDownEvent,
            new StylusDownEventHandler((_, e) => stylusContacts[e.StylusDevice.Id] = new StylusContact(null)), handledEventsToo: true);
        foreach (Button button in new[] { StartRecordButton, StopRecordButton })
        {
            button.AddHandler(PreviewStylusDownEvent,
                new StylusDownEventHandler((_, e) => stylusContacts[e.StylusDevice.Id] = new StylusContact(button)), handledEventsToo: true);
            button.PreviewMouseLeftButtonDown += (_, e) =>
            {
                if (e.StylusDevice is { } stylus &&
                    stylusContacts.TryGetValue(stylus.Id, out StylusContact? contact) && contact.RecordButton != button)
                    e.Handled = true;
            };
        }

        AddHandler(PreviewStylusUpEvent, new StylusEventHandler((_, e) =>
        {
            // 離した後にマウスの操作が届くことがあるので、届き終えてから消す。同じ番号の次の操作は消さない。
            int id = e.StylusDevice.Id;
            if (stylusContacts.TryGetValue(id, out StylusContact? contact))
                Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                {
                    if (stylusContacts.TryGetValue(id, out StylusContact? current) && ReferenceEquals(current, contact))
                        stylusContacts.Remove(id);
                });
        }), handledEventsToo: true);
        AddHandler(PreviewMouseUpEvent, new MouseButtonEventHandler((_, e) =>
        {
            if (e.ChangedButton == MouseButton.Left && e.StylusDevice is { } stylus)
                stylusContacts.Remove(stylus.Id);
        }), handledEventsToo: true);
    }

    internal int StylusContactCountForTests => stylusContacts.Count;

    private void OnStartRecordClick(object sender, RoutedEventArgs e)
    {
        AppSnapshot latest = controller.GetSnapshot();
        if (!latest.Overlay.IsOpen && !isSaveAsOverlayOpen && latest.CanStartRecording)
            controller.StartRecording();
        ApplySnapshot(controller.GetSnapshot());
    }

    private void OnStopRecordClick(object sender, RoutedEventArgs e)
    {
        AppSnapshot latest = controller.GetSnapshot();
        if (!latest.Overlay.IsOpen && !isSaveAsOverlayOpen && latest.IsRecording && latest.CanStopRecording)
            controller.StopRecording();
        ApplySnapshot(controller.GetSnapshot());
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
