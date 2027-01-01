using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HwSoundMix.App.Core;
using HwSoundMix.App.Demo;
using HwSoundMix.App.Theme;
using HwSoundMix.Recording;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.App.Tests;

/// <summary>録音の画面。機器もWindowsのダイアログも使わず、一時フォルダへ合成音を録音する。</summary>
[TestClass]
public sealed class RecordingUiTests
{
    private const string ScreenshotEnvVar = "HW_UI_SCREENSHOT_DIR";
    private const string Unset = "未設定（保存先を選ぶと録音できます）";

    private sealed class FakeFolderPicker : IFolderPicker
    {
        public string? Result;
        public int Calls;
        public string? Initial;
        public Exception? Error;
        public string? PickFolder(Window owner, string? initialDirectory)
        {
            Calls++;
            Initial = initialDirectory;
            if (Error is not null) throw Error;
            return Result;
        }
    }

    private sealed class MemoryStore(AppSettingsData initial) : IAppSettingsStore
    {
        private volatile AppSettingsData current = initial;
        public volatile bool Fail;
        public AppSettingsData Load() => current;
        public void Save(AppSettingsData settings)
        {
            if (Fail) throw new IOException($"{settings.RecordingDirectory} is read-only");
            current = settings;
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string root = Directory.CreateTempSubdirectory("hwsm-recording-ui-").FullName;
        public readonly string Folder;
        public readonly DemoRuntime Runtime = new(populateMockLayout: true, autoFeedAudio: true);
        public readonly FakeFolderPicker Picker = new();
        public readonly MemoryStore Store;
        public readonly MainWindow Window;

        public Fixture(bool folderSet = false, ThemePreference theme = ThemePreference.Light)
        {
            Folder = Directory.CreateDirectory(Path.Combine(root, "録音 保存先")).FullName;
            Store = new MemoryStore(new AppSettingsData(theme, folderSet ? Folder : null));
            // 合成の入出力を使い、画面は通常モードで動かす。
            Window = new MainWindow(Runtime.Controller, isDemoMode: false, ownsController: false,
                onShutdownRequestedAsync: null, settingsStore: Store, folderPicker: Picker);
            Window.StopPollingForTests();
        }

        public AppController Ui => Runtime.Controller;
        public AppSnapshot S => Ui.GetSnapshot();
        public Button StartRecord => Window.StartRecordButtonForTests;
        public Button StopRecord => Window.StopRecordButtonForTests;

        // いま見えている録音ボタン。同時に両方は見えない。
        public Button Record
        {
            get
            {
                Assert.IsFalse(StartRecord.Visibility == Visibility.Visible && StopRecord.Visibility == Visibility.Visible);
                return StopRecord.Visibility == Visibility.Visible ? StopRecord : StartRecord;
            }
        }
        public Border Badge => Window.RecordingStatusBadgeForTests;

        public void Refresh() => Window.ForceApplySnapshotForTests();

        public void ShowOffscreen()
        {
            Window.WindowStartupLocation = WindowStartupLocation.Manual;
            Window.Left = Window.Top = -10000;
            Window.ShowInTaskbar = false;
            Window.Show();
        }

        public void Start(AppMode mode)
        {
            if (mode == AppMode.Preview) Ui.StartPreview();
            else if (mode == AppMode.Checking) Ui.StartCheck();
            else Ui.StartSend();
            WaitFor(() => S.Mode == mode && !S.IsStarting, $"{mode}の開始");
            Refresh();
        }

        public void StopAll()
        {
            Ui.StopAll();
            WaitFor(() => S is { Mode: AppMode.Stopped, IsStopping: false }, "全体の停止");
            Refresh();
        }

        public void WaitFor(Func<bool> condition, string what)
        {
            long started = Stopwatch.GetTimestamp();
            while (!condition())
            {
                Assert.IsLessThan(15.0, Stopwatch.GetElapsedTime(started).TotalSeconds, $"{what}を確認できません");
                StaTestRunner.PumpDispatcher();
                Thread.Sleep(5);
            }
        }

        public void WaitForSave()
        {
            Assert.IsTrue(Window.WaitForSettingsSave(TimeSpan.FromSeconds(10)));
            StaTestRunner.PumpDispatcher();
        }

        public void OpenSettings()
        {
            Ui.OpenSettingsOverlay();
            Refresh();
            Assert.IsNotNull(Window.OverlayPickRecordingFolderButtonForTests);
        }

        public void Dispose()
        {
            Window.Close();
            Runtime.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }

    private static void Click(Button button)
    {
        InvokeWithoutPumping(button);
        StaTestRunner.PumpDispatcher();
    }

    // 読み上げソフトなどからの操作。Clickは後で届くよう予約される。無効なボタンでは例外になる。
    private static void InvokeWithoutPumping(Button button) =>
        ((IInvokeProvider)UIElementAutomationPeer.CreatePeerForElement(button)!.GetPattern(PatternInterface.Invoke)!).Invoke();

    private static Action<AppSnapshot> ApplySnapshotOf(MainWindow window) => typeof(MainWindow)
        .GetMethod("ApplySnapshot", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
        .CreateDelegate<Action<AppSnapshot>>(window);

    private static string Label(Button button) =>
        ((StackPanel)button.Content).Children.OfType<TextBlock>().Single().Text;

    private static void AssertDisabledWithReason(Button button, string reason)
    {
        Assert.AreEqual(Visibility.Visible, button.Visibility);
        Assert.IsFalse(button.IsEnabled);
        Assert.Contains(reason, (string)button.ToolTip);
        Assert.AreEqual(button.ToolTip, AutomationProperties.GetHelpText(button));
        Assert.IsTrue(ToolTipService.GetShowOnDisabled(button));
    }

    [TestMethod]
    public void SavedFolderIsLoadedAndThemeAndFolderKeepEachOther() => StaTestRunner.Run(() =>
    {
        using var f = new Fixture(folderSet: true, theme: ThemePreference.Dark);
        Assert.AreEqual(f.Folder, f.S.RecordingDirectory);

        f.Window.SelectThemePreference(ThemePreference.Light);
        f.WaitForSave();
        Assert.AreEqual(new AppSettingsData(ThemePreference.Light, f.Folder), f.Store.Load());

        f.OpenSettings();
        Assert.AreEqual(f.Folder, f.Window.OverlayRecordingFolderTextForTests!.Text);
        Click(f.Window.OverlayPickRecordingFolderButtonForTests!); // 取り消し
        Assert.AreEqual(1, f.Picker.Calls);
        Assert.AreEqual(f.Folder, f.Picker.Initial);
        Assert.AreEqual(f.Folder, f.S.RecordingDirectory);

        Click(f.Window.OverlayClearRecordingFolderButtonForTests!);
        f.WaitForSave();
        Assert.AreEqual(new AppSettingsData(ThemePreference.Light), f.Store.Load());
        Assert.IsNull(f.S.RecordingDirectory);
        Assert.AreEqual(Unset, f.Window.OverlayRecordingFolderTextForTests!.Text);

        f.Picker.Result = f.Folder;
        Click(f.Window.OverlayPickRecordingFolderButtonForTests!);
        f.WaitForSave();
        Assert.AreEqual(new AppSettingsData(ThemePreference.Light, f.Folder), f.Store.Load());
        Assert.AreEqual(f.Folder, f.S.RecordingDirectory);
        Assert.AreEqual(f.Folder, f.Window.OverlayRecordingFolderTextForTests!.Text);
    });

    [TestMethod]
    public void SaveFailureNoticeNeverShowsPathAndClearsAfterSuccess() => StaTestRunner.Run(() =>
    {
        using var f = new Fixture();
        f.OpenSettings();
        f.Store.Fail = true;
        f.Picker.Result = f.Folder;
        Click(f.Window.OverlayPickRecordingFolderButtonForTests!);
        f.WaitForSave();
        const string notice = "設定を保存できませんでした。次回起動時は元の設定に戻ることがあります。";
        Assert.AreEqual(notice, f.Window.ThemeSaveErrorNoticeForTests);
        Assert.AreEqual(notice, f.Window.LastPoliteAnnouncementForTests);
        Assert.AreEqual(f.Folder, f.S.RecordingDirectory); // 今回の起動中は使える

        // 保存先も未保存のままなので、配色だけの失敗とは言わない。
        f.Window.SelectThemePreference(ThemePreference.Dark);
        f.WaitForSave();
        Assert.AreEqual(notice, f.Window.ThemeSaveErrorNoticeForTests);

        f.Store.Fail = false;
        f.Window.SelectThemePreference(ThemePreference.Light);
        f.WaitForSave();
        Assert.IsNull(f.Window.ThemeSaveErrorNoticeForTests);
        Assert.AreEqual(new AppSettingsData(ThemePreference.Light, f.Folder), f.Store.Load());

        f.Store.Fail = true;
        f.Window.SelectThemePreference(ThemePreference.Dark);
        f.WaitForSave();
        Assert.StartsWith("表示モードを保存できませんでした。", f.Window.ThemeSaveErrorNoticeForTests!);
    });

    [TestMethod]
    public void FolderCanBeChangedOnlyWhileStopped() => StaTestRunner.Run(() =>
    {
        using var f = new Fixture(folderSet: true);
        f.OpenSettings();
        string[] texts = [.. f.Window.OverlayBodyPanelForTests.Children.OfType<StackPanel>()
            .SelectMany(p => p.Children.OfType<TextBlock>()).Select(t => t.Text)];
        CollectionAssert.Contains(texts, "録音");
        CollectionAssert.Contains(texts, "OBS 等でデスクトップ音声や元アプリの音声を同時録音していると音が二重になります。" +
            "ミキサーの録音ファイルを使う場合は、録画側のデスクトップ音声トラックを分けるかミュートしてください。");
        AssertEditable(f, true);
        f.Ui.CloseOverlay();

        foreach (AppMode mode in new[] { AppMode.Checking, AppMode.Sending })
        {
            f.Start(mode);
            f.OpenSettings();
            AssertEditable(f, false);
            Assert.AreEqual("保存先の変更は停止中に行えます。", f.Window.OverlayRecordingFolderHintForTests!.Text);
            // 開いたまま停止しても、その場で押せるようになる。
            f.StopAll();
            AssertEditable(f, true);
            f.Ui.CloseOverlay();
            f.Refresh();
        }
        Assert.AreEqual(0, f.Picker.Calls);
    });

    private static void AssertEditable(Fixture f, bool expected)
    {
        Assert.AreEqual(expected, f.Window.OverlayPickRecordingFolderButtonForTests!.IsEnabled);
        Assert.AreEqual(expected, f.Window.OverlayClearRecordingFolderButtonForTests!.IsEnabled);
        Assert.AreEqual(expected ? Visibility.Collapsed : Visibility.Visible,
            f.Window.OverlayRecordingFolderHintForTests!.Visibility);
    }

    [TestMethod]
    public void RecordButtonStartsAndStopsWithoutStoppingSend() => StaTestRunner.Run(() =>
    {
        using var f = new Fixture();
        Assert.AreEqual(Visibility.Collapsed, f.Record.Visibility);
        Assert.AreEqual(Visibility.Collapsed, f.Badge.Visibility);
        f.Start(AppMode.Preview);
        Assert.AreEqual(Visibility.Collapsed, f.Record.Visibility);
        f.StopAll();

        f.Start(AppMode.Checking);
        Assert.AreEqual("録音を開始", Label(f.Record));
        AssertDisabledWithReason(f.Record, "保存先が未設定");
        f.StopAll();
        f.Ui.SetRecordingDirectory(f.Folder);
        f.Start(AppMode.Sending);
        string status = f.Window.StatusTextBlockForTests.Text;
        Assert.IsTrue(f.Record.IsEnabled);

        Click(f.Record);
        Assert.IsTrue(f.S.IsRecording, f.S.Notice);
        Assert.AreEqual("録音を停止", Label(f.Record));
        Assert.AreEqual("録音を停止", AutomationProperties.GetName(f.Record));
        Assert.IsTrue(f.Record.IsEnabled);
        Assert.AreEqual(Visibility.Visible, f.Badge.Visibility);
        Assert.AreEqual("録音中", f.Window.RecordingStatusTextForTests.Text);
        Assert.AreEqual("録音中", AutomationProperties.GetName(f.Badge));
        Assert.AreEqual("録音中", f.Window.LastPoliteAnnouncementForTests);
        Assert.AreEqual(status, f.Window.StatusTextBlockForTests.Text);

        Thread.Sleep(200); // 実時間で動く合成から、いくらか録音する
        Click(f.Record);
        f.WaitFor(() => f.S is { IsRecording: false, IsStoppingRecording: false }, "録音の終了");
        f.Refresh();
        Assert.AreEqual(AppMode.Sending, f.S.Mode);
        Assert.AreEqual(status, f.Window.StatusTextBlockForTests.Text);
        Assert.AreEqual(Visibility.Collapsed, f.Badge.Visibility);
        Assert.AreEqual("録音を開始", Label(f.Record));
        Assert.IsTrue(f.Record.IsEnabled);
        Assert.AreEqual("録音を終了しました", f.Window.LastPoliteAnnouncementForTests);
        string session = Directory.GetDirectories(f.Folder).Single();
        Assert.IsTrue(File.Exists(Path.Combine(session, "session.complete.json")));
        Assert.HasCount(7, Directory.GetFiles(session, "*.wav"));
    });

    [TestMethod]
    public void EmergencyStopWorksFromRecordButtonAndHeldKeysDoNotToggle() => StaTestRunner.Run(() =>
    {
        using var f = new Fixture(folderSet: true);
        f.Start(AppMode.Sending);
        Assert.IsTrue(f.Window.DispatchKeyDown(Key.Enter, false, false, f.Record, isRepeat: true));
        Assert.IsTrue(f.Window.DispatchKeyDown(Key.Space, false, false, f.Record, isRepeat: true));
        // 選択中の場所は録音の開始や終了で移る。移り得る先でも、押し続けたキーを受け付けない。
        foreach (Button next in new[] { f.StopRecord, f.Window.StopSendButtonForTests, f.Window.StopAllButtonForTests })
        {
            Assert.IsTrue(f.Window.DispatchKeyDown(Key.Enter, false, false, next, isRepeat: true));
            Assert.IsTrue(f.Window.DispatchKeyDown(Key.Space, false, false, next, isRepeat: true));
            Assert.IsFalse(f.Window.DispatchKeyDown(Key.Enter, false, false, next));
        }
        Assert.IsFalse(f.Window.DispatchKeyDown(Key.Enter, false, false, f.Record));
        Assert.IsFalse(f.S.IsRecording);

        // Tab順は見た目の順（設定、録音、送信を停止）。
        Assert.IsTrue(f.Window.TryHandleRegionTab(f.Record, reverse: false, f.S));
        Assert.AreSame(f.Window.StopSendButtonForTests, f.Window.LastRegionTabTargetForTests);
        Assert.IsTrue(f.Window.TryHandleRegionTab(f.Window.StopSendButtonForTests, reverse: true, f.S));
        Assert.AreSame(f.Record, f.Window.LastRegionTabTargetForTests);

        Click(f.Record);
        Assert.IsTrue(f.S.IsRecording);
        Assert.IsTrue(f.Window.DispatchKeyDown(Key.S, ctrl: true, shift: true, f.Record));
        f.WaitFor(() => f.S is { Mode: AppMode.Stopped, IsStopping: false, IsStoppingRecording: false }, "緊急停止");
        f.Refresh();
        Assert.AreEqual(Visibility.Collapsed, f.Record.Visibility);
        Assert.AreEqual(Visibility.Collapsed, f.Badge.Visibility);
        Assert.IsTrue(File.Exists(Path.Combine(Directory.GetDirectories(f.Folder).Single(), "session.complete.json")));
    });

    [TestMethod]
    public void SettingsTabRingIncludesFolderButtonsOnlyWhileUsable() => StaTestRunner.Run(() =>
    {
        using var f = new Fixture();
        f.OpenSettings();
        Button pick = f.Window.OverlayPickRecordingFolderButtonForTests!;
        Button clear = f.Window.OverlayClearRecordingFolderButtonForTests!;
        UIElement theme = f.Window.OverlayThemeButtonsForTests[ThemePreference.Light];
        UIElement? Next(UIElement from, bool reverse = false)
        {
            Assert.IsTrue(f.Window.DispatchKeyDown(Key.Tab, false, reverse, from));
            return f.Window.LastOverlayTabTargetForTests;
        }

        Assert.AreSame(theme, Next(f.Window.OverlayAutoReduceButtonForTests!));
        Assert.AreSame(pick, Next(theme));
        Assert.AreSame(clear, Next(pick));
        UIElement? close = Next(clear);
        Assert.AreEqual(FocusArea.OverlayCloseButton, f.S.Focus.Area);
        Assert.AreSame(clear, Next(close!, reverse: true));
        Assert.AreSame(theme, Next(pick, reverse: true));
        Assert.IsTrue(f.Window.DispatchKeyDown(Key.Escape, false, false, pick));
        Assert.IsFalse(f.S.Overlay.IsOpen);

        f.Start(AppMode.Sending);
        f.OpenSettings();
        f.Ui.SetFocus(new FocusTarget(FocusArea.OverlayThemeGroup));
        Assert.IsTrue(f.Window.DispatchKeyDown(Key.Tab, false, false, null));
        Assert.AreEqual(FocusArea.OverlayCloseButton, f.S.Focus.Area);
    });

    [TestMethod]
    public void EveryStateExplainsItselfAndFailureIsAnnouncedOnce() => StaTestRunner.Run(() =>
    {
        using var f = new Fixture(folderSet: true);
        Action<AppSnapshot> apply = ApplySnapshotOf(f.Window);
        f.Start(AppMode.Sending);
        AppSnapshot sending = f.S;

        apply(sending with { CanStartRecording = false });
        AssertDisabledWithReason(f.Record, "前の録音の終了を確認できるまで");
        apply(sending with { CanStartRecording = false, IsStarting = true });
        AssertDisabledWithReason(f.Record, "処理が終わるまで");
        apply(sending with { CanStartRecording = false, Sources = [] });
        AssertDisabledWithReason(f.Record, "取得中の音源がない");

        apply(sending with { IsRecording = true, CanStartRecording = false, CanStopRecording = true });
        apply(sending with { IsStoppingRecording = true, CanStartRecording = false });
        Assert.AreEqual("録音停止中", Label(f.Record));
        AssertDisabledWithReason(f.Record, "ファイルを仕上げています");
        Assert.AreEqual("録音停止中", f.Window.RecordingStatusTextForTests.Text);
        Assert.AreEqual("録音停止中", f.Window.LastPoliteAnnouncementForTests);

        const string failure = "録音を続けられませんでした（未完ファイルが残っている可能性があります）。送信とモニター出力は継続中です。";
        int announced = f.Window.PoliteAnnouncementCountForTests;
        apply(sending with { Notice = failure, NoticeVersion = sending.NoticeVersion + 1 });
        Assert.AreEqual(failure, f.Window.LastPoliteAnnouncementForTests);
        Assert.AreEqual(announced + 1, f.Window.PoliteAnnouncementCountForTests);
        Assert.AreEqual(failure, f.Window.FooterNoticeTextForTests.Text);

        // 同じ失敗は、続いている出力が変わっても、ほかの案内から戻っても読み直さない。表示は更新する。
        const string changed = "録音を続けられませんでした（未完ファイルが残っている可能性があります）。送信は継続中です。";
        apply(sending with { Notice = changed, NoticeVersion = sending.NoticeVersion + 1 });
        Assert.AreEqual(changed, f.Window.FooterNoticeTextForTests.Text);
        apply(sending with { Notice = null, NoticeVersion = sending.NoticeVersion + 1 });
        apply(sending with { Notice = failure, NoticeVersion = sending.NoticeVersion + 1 });
        Assert.AreEqual(failure, f.Window.FooterNoticeTextForTests.Text);
        Assert.AreEqual(announced + 1, f.Window.PoliteAnnouncementCountForTests);
        // 次の失敗は、同じ文でも読む。
        apply(sending with { Notice = failure, NoticeVersion = sending.NoticeVersion + 2 });
        Assert.AreEqual(announced + 2, f.Window.PoliteAnnouncementCountForTests);
        Assert.AreEqual(failure, f.Window.LastPoliteAnnouncementForTests);

        apply(sending with { Mode = AppMode.Error, CanStartRecording = false });
        Assert.AreEqual(Visibility.Collapsed, f.Record.Visibility);
    });

    // 画面の更新より前に裏で状態が変わっても、ボタンに出ていた操作と逆のことはしない。
    [TestMethod]
    public void ClickNeverPerformsTheOppositeOfTheShownAction() => StaTestRunner.Run(() =>
    {
        using var f = new Fixture(folderSet: true);
        var handles = new List<LiveRecordingHandle>();
        f.Ui.OnRecordingHandleCreated = handles.Add;
        f.Start(AppMode.Sending);
        Click(f.Record);
        handles.Single().StopRequest!(RecordingFailureKind.Overflow); // 保存失敗と同じ経路の自動停止
        f.Ui.CheckMonitorNow();
        f.WaitFor(() => f.S is { IsRecording: false, IsStoppingRecording: false, CanStartRecording: true }, "自動停止");
        Assert.AreEqual("録音を停止", Label(f.Record));
        Click(f.Record);
        Assert.HasCount(1, handles);
        Assert.IsFalse(f.S.IsRecording);
        Assert.AreEqual("録音を開始", Label(f.Record)); // 画面だけを最新にする

        f.Ui.StartRecording();
        Assert.IsTrue(f.S.IsRecording);
        Assert.AreEqual("録音を開始", Label(f.Record));
        Click(f.Record);
        Assert.IsTrue(f.S.IsRecording);
        Assert.AreEqual("録音を停止", Label(f.Record));
        Click(f.Record);
        Assert.IsFalse(f.S.IsRecording);
        Assert.HasCount(2, handles);
        f.WaitFor(() => !f.S.IsStoppingRecording, "録音の終了");
    });

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetKeyboardState(byte[] state);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetKeyboardState(byte[] state);

    // WPFは左ボタンの状態をスレッドのキー状態から読む。このスレッドの表だけを変え、実際の入力は送らない。
    private static void SetLeftButtonState(bool down)
    {
        var keys = new byte[256];
        Assert.IsTrue(GetKeyboardState(keys));
        keys[1] = down ? (byte)0x80 : (byte)0;
        Assert.IsTrue(SetKeyboardState(keys));
    }

    private static void RaiseKey(Button button, Key key, bool down)
    {
        PresentationSource source = PresentationSource.FromVisual(button)!;
        foreach (RoutedEvent routed in down
            ? new[] { Keyboard.PreviewKeyDownEvent, Keyboard.KeyDownEvent }
            : [Keyboard.PreviewKeyUpEvent, Keyboard.KeyUpEvent])
            button.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = routed });
    }

    private static void RaiseMouse(Button button, bool down, StylusDevice? stylus = null)
    {
        if (down && !button.IsMouseCaptured)
        {
            // マウスが窓の上に来たことがないと、WPFは左ボタンを常に離した状態とみなす。
            Assert.IsTrue(button.CaptureMouse());
            button.ReleaseMouseCapture();
        }
        SetLeftButtonState(down);
        bool handled = false;
        foreach (RoutedEvent routed in down
            ? new[] { Mouse.PreviewMouseDownEvent, Mouse.MouseDownEvent }
            : [Mouse.PreviewMouseUpEvent, Mouse.MouseUpEvent])
        {
            // 本物の入力と同じく、先のイベントで処理済みなら、次のイベントも処理済みで届く。
            var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left, stylus) { RoutedEvent = routed, Handled = handled };
            button.RaiseEvent(args);
            handled = args.Handled;
        }
    }

    // WPFには指やペンの装置を作る公開の方法がない。番号だけを持つ見本を作る。実際の入力は送らない。
    private static StylusDevice FakeStylus(int id)
    {
        const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        Type type = typeof(StylusDevice).Assembly.GetType("System.Windows.Input.StylusWisp.WispStylusDevice", throwOnError: true)!;
        object device = RuntimeHelpers.GetUninitializedObject(type);
        type.GetField("_id", Any)!.SetValue(device, id);
        var stylus = (StylusDevice)Activator.CreateInstance(typeof(StylusDevice), Any, null, [device], null)!;
        Assert.AreEqual(id, stylus.Id);
        return stylus;
    }

    private static void TouchDown(UIElement element, StylusDevice stylus)
    {
        element.RaiseEvent(new StylusDownEventArgs(stylus, 0) { RoutedEvent = Stylus.PreviewStylusDownEvent });
        element.RaiseEvent(new StylusDownEventArgs(stylus, 0) { RoutedEvent = Stylus.StylusDownEvent });
    }

    private static void TouchUp(UIElement element, StylusDevice stylus)
    {
        element.RaiseEvent(new StylusEventArgs(stylus, 0) { RoutedEvent = Stylus.PreviewStylusUpEvent });
        element.RaiseEvent(new StylusEventArgs(stylus, 0) { RoutedEvent = Stylus.StylusUpEvent });
    }

    private static void Tap(Button button, StylusDevice stylus)
    {
        TouchDown(button, stylus);
        RaiseMouse(button, down: true, stylus);
        Assert.IsTrue(button.IsPressed);
        TouchUp(button, stylus);
        RaiseMouse(button, down: false, stylus);
    }

    private static void Press(Button button, bool mouse)
    {
        if (mouse) RaiseMouse(button, down: true);
        else RaiseKey(button, Key.Space, down: true);
        Assert.IsTrue(button.IsPressed, $"ボタンが押された状態になりません（左ボタン {Mouse.LeftButton}、捕捉 {button.IsMouseCaptured}）");
    }

    private static void Release(Button button, bool mouse)
    {
        if (mouse) RaiseMouse(button, down: false);
        else RaiseKey(button, Key.Space, down: false);
    }

    // 押している間に裏で録音が終わり、画面も変わる。入力を割り込ませないよう、画面の処理は回さない。
    private static void AutoStopAndRefresh(Fixture f, LiveRecordingHandle handle)
    {
        handle.StopRequest!(RecordingFailureKind.Overflow);
        f.Ui.CheckMonitorNow();
        Assert.IsTrue(SpinWait.SpinUntil(
            () => f.S is { IsRecording: false, IsStoppingRecording: false, CanStartRecording: true }, 15_000), "自動停止");
        f.Refresh();
        Assert.AreEqual("録音を開始", Label(f.Record));
        Assert.IsTrue(f.Record.IsEnabled);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ReleasingAfterShownActionChangedDoesNothing(bool mouse) => StaTestRunner.Run(() =>
    {
        using var f = new Fixture(folderSet: true);
        var handles = new List<LiveRecordingHandle>();
        f.Ui.OnRecordingHandleCreated = handles.Add;
        f.ShowOffscreen();
        f.Start(AppMode.Sending);
        try
        {
            Press(f.StartRecord, mouse);
            Release(f.StartRecord, mouse);
            Assert.IsTrue(f.S.IsRecording); // 変化がなければ、離したときに始まる

            Press(f.StopRecord, mouse);
            AutoStopAndRefresh(f, handles.Single());
            ReleaseOnBoth();
            Assert.HasCount(1, handles);
            Assert.IsFalse(f.S.IsRecording);

            // 逆向き。押している間に録音が始まっていても、止めない。
            Press(f.StartRecord, mouse);
            f.Ui.StartRecording();
            f.Refresh();
            ReleaseOnBoth();
            Assert.IsTrue(f.S.IsRecording);
            Assert.HasCount(2, handles);

            Press(f.StopRecord, mouse);
            Release(f.StopRecord, mouse);
            Assert.IsFalse(f.S.IsRecording);
            f.WaitFor(() => !f.S.IsStoppingRecording, "録音の終了");
        }
        finally
        {
            SetLeftButtonState(false);
        }

        // 離した合図は、元のボタンにも、入れ替わって見えているボタンにも届き得る。
        void ReleaseOnBoth()
        {
            Release(f.StartRecord, mouse);
            Release(f.StopRecord, mouse);
            StaTestRunner.PumpDispatcher();
        }
    });

    // 指やペンで触れてから、マウスの操作として届くまでに、ボタンが入れ替わる場合。
    [TestMethod]
    [DataRow(false)] // 触れている間に届く
    [DataRow(true)] // 離した後にまとめて届く
    public void TouchPromotedAfterButtonsSwappedDoesNothing(bool afterUp) => StaTestRunner.Run(() =>
    {
        using var f = new Fixture(folderSet: true);
        var handles = new List<LiveRecordingHandle>();
        f.Ui.OnRecordingHandleCreated = handles.Add;
        f.ShowOffscreen();
        f.Start(AppMode.Sending);
        StylusDevice finger = FakeStylus(11), other = FakeStylus(12);
        try
        {
            Tap(f.StartRecord, finger);
            Assert.IsTrue(f.S.IsRecording); // 普通のタッチでは始まる

            TouchDown(f.StopRecord, finger);
            AutoStopAndRefresh(f, handles.Single());
            Promote(f.StartRecord);
            Assert.HasCount(1, handles);
            Assert.IsFalse(f.S.IsRecording);

            // 逆向き。触れている間に録音が始まっていても、止めない。
            TouchDown(f.StartRecord, finger);
            f.Ui.StartRecording();
            f.Refresh();
            Promote(f.StopRecord);
            Assert.IsTrue(f.S.IsRecording);
            Assert.HasCount(2, handles);

            // 無効なボタンに触れた操作は、後ろの画面へ届く。入れ替わったボタンを押したことにしない。
            TouchDown((UIElement)f.StopRecord.Parent, finger);
            AutoStopAndRefresh(f, handles[1]);
            Promote(f.StartRecord);
            Assert.HasCount(2, handles);
            Assert.IsFalse(f.S.IsRecording);

            // 拒否した後も、同じ指、別の指、通常のマウスで操作できる。
            Tap(f.StartRecord, finger);
            Assert.IsTrue(f.S.IsRecording);
            Tap(f.StopRecord, other);
            Assert.IsFalse(f.S.IsRecording);
            f.WaitFor(() => f.S is { IsStoppingRecording: false, CanStartRecording: true }, "録音の終了");
            f.Refresh();
            TouchDown(f.Window, finger); // 別の指が触れたままでも、マウスには影響しない
            Press(f.StartRecord, mouse: true);
            Release(f.StartRecord, mouse: true);
            Assert.IsTrue(f.S.IsRecording);
            Press(f.StopRecord, mouse: true);
            Release(f.StopRecord, mouse: true);
            Assert.IsFalse(f.S.IsRecording);
            f.WaitFor(() => !f.S.IsStoppingRecording, "録音の終了");
        }
        finally
        {
            SetLeftButtonState(false);
        }

        void Promote(Button shown)
        {
            if (afterUp) TouchUp(f.Window, finger);
            RaiseMouse(shown, down: true, finger);
            Assert.IsFalse(shown.IsPressed);
            if (!afterUp) TouchUp(f.Window, finger);
            RaiseMouse(shown, down: false, finger);
            StaTestRunner.PumpDispatcher();
        }
    });

    [TestMethod]
    public void TouchRecordsAreForgottenOnceReleased() => StaTestRunner.Run(() =>
    {
        using var f = new Fixture(folderSet: true);
        f.ShowOffscreen();
        f.Start(AppMode.Sending);
        StylusDevice finger = FakeStylus(21), other = FakeStylus(22);
        try
        {
            TouchDown(f.StartRecord, finger);
            TouchDown(f.StartRecord, other);
            Assert.AreEqual(2, f.Window.StylusContactCountForTests);

            // マウスの操作が届かなくても、離せば消える。離した直後に届く操作のため、すぐには消さない。
            TouchUp(f.Window, finger);
            Assert.AreEqual(2, f.Window.StylusContactCountForTests);
            StaTestRunner.PumpDispatcher();
            Assert.AreEqual(1, f.Window.StylusContactCountForTests);
            RaiseMouse(f.StartRecord, down: false, other);
            Assert.AreEqual(0, f.Window.StylusContactCountForTests);

            // 消す前に同じ番号で触れ直したら、新しい方を残す。
            TouchDown(f.StartRecord, finger);
            TouchUp(f.StartRecord, finger);
            TouchDown(f.Window, finger);
            StaTestRunner.PumpDispatcher();
            Assert.AreEqual(1, f.Window.StylusContactCountForTests);
            RaiseMouse(f.StartRecord, down: true, finger);
            Assert.IsFalse(f.StartRecord.IsPressed);
            RaiseMouse(f.StartRecord, down: false, finger);
            Assert.IsFalse(f.S.IsRecording);
            Assert.AreEqual(0, f.Window.StylusContactCountForTests);
        }
        finally
        {
            SetLeftButtonState(false);
        }
    });

    [TestMethod]
    public void DelayedAutomationInvokeNeverPerformsTheOppositeAction() => StaTestRunner.Run(() =>
    {
        using var f = new Fixture(folderSet: true);
        var handles = new List<LiveRecordingHandle>();
        f.Ui.OnRecordingHandleCreated = handles.Add;
        f.Start(AppMode.Sending);
        Click(f.StartRecord);

        InvokeWithoutPumping(f.StopRecord);
        AutoStopAndRefresh(f, handles.Single()); // 予約されたClickより先に、画面が［録音を開始］へ変わる
        Assert.AreEqual(Visibility.Collapsed, f.StopRecord.Visibility);
        StaTestRunner.PumpDispatcher();
        Assert.HasCount(1, handles);
        Assert.IsFalse(f.S.IsRecording);

        InvokeWithoutPumping(f.StartRecord);
        f.Ui.StartRecording();
        f.Refresh();
        Assert.AreEqual(Visibility.Collapsed, f.StartRecord.Visibility);
        StaTestRunner.PumpDispatcher();
        Assert.HasCount(2, handles);
        Assert.IsTrue(f.S.IsRecording);
    });

    [TestMethod]
    public void OverlaysBlockRecordButtonLikeOtherStartButtons() => StaTestRunner.Run(() =>
    {
        using var f = new Fixture(folderSet: true);
        int created = 0;
        f.Ui.OnRecordingHandleCreated = _ => created++;
        (string Name, Action Open, Action Close)[] overlays =
        [
            ("設定", f.Ui.OpenSettingsOverlay, f.Ui.CloseOverlay),
            ("音源の追加", f.Ui.OpenAddSourceOverlay, f.Ui.CloseOverlay),
            ("送り先の追加", f.Ui.OpenAddDestinationOverlay, f.Ui.CloseOverlay),
            ("別名で保存", () => f.Window.OpenSaveAsOverlay("名前"),
                () => Assert.IsTrue(f.Window.DispatchKeyDown(Key.Escape, false, false, null)))
        ];
        foreach (AppMode mode in new[] { AppMode.Checking, AppMode.Sending })
        {
            f.Start(mode);
            foreach (bool recording in new[] { false, true })
            {
                if (recording) Click(f.Record);
                int before = created;
                foreach ((string name, Action open, Action close) in overlays)
                {
                    string where = $"{mode}-{recording}-{name}";
                    if (name != "別名で保存")
                    {
                        // 開いた直後、画面の更新より前に押しても受け付けない。
                        open();
                        Assert.IsTrue(f.Record.IsEnabled, where);
                        Click(f.Record);
                    }
                    else
                    {
                        open();
                        Assert.AreEqual("［すべて停止］はいつでも、［送信を停止］は送信中に使えます。",
                            ((TextBlock)f.Window.FindName("OverlayFooterHintText")).Text, where);
                    }
                    Assert.IsTrue(f.S.Overlay.IsOpen || f.Window.IsSaveAsOverlayOpen, where);
                    AssertDisabledWithReason(f.Record, "開いている画面を閉じてください");
                    Assert.AreEqual(recording, f.S.IsRecording, where);
                    Assert.AreEqual(before, created, where);
                    Assert.IsTrue(f.Window.StopAllButtonForTests.IsEnabled, where);
                    Assert.AreEqual(mode == AppMode.Sending, f.Window.StopSendButtonForTests is { IsEnabled: true, Visibility: Visibility.Visible }, where);

                    close();
                    f.Refresh();
                    Assert.IsFalse(f.S.Overlay.IsOpen || f.Window.IsSaveAsOverlayOpen, where);
                    Assert.IsTrue(f.Record.IsEnabled, where);
                }
            }
            f.StopAll(); // 録音中なら、すべて停止で録音も終わる
            Assert.IsFalse(f.S.IsRecording);
        }
    });

    [TestMethod]
    public void FolderPickerFailureKeepsFolderAndShowsSafeNotice() => StaTestRunner.Run(() =>
    {
        const string notice = "録音の保存先を選べませんでした。保存先は変更していません。もう一度お試しください。";
        using var f = new Fixture(folderSet: true);
        f.OpenSettings();
        Button pick = f.Window.OverlayPickRecordingFolderButtonForTests!;
        TextBlock hint = f.Window.OverlayRecordingFolderHintForTests!;
        Assert.AreEqual(Visibility.Collapsed, hint.Visibility);
        int announced = f.Window.PoliteAnnouncementCountForTests;
        Exception[] errors =
        [
            new IOException(f.Folder), new UnauthorizedAccessException(f.Folder), new COMException(f.Folder),
            new InvalidOperationException(f.Folder)
        ];
        foreach (Exception error in errors)
        {
            f.Picker.Error = error;
            Click(pick);
            Assert.AreEqual(Visibility.Visible, hint.Visibility);
            Assert.AreEqual(notice, hint.Text);
            Assert.AreEqual(notice, f.Window.LastPoliteAnnouncementForTests);
            Assert.AreEqual(++announced, f.Window.PoliteAnnouncementCountForTests);
            Assert.AreEqual(f.Folder, f.S.RecordingDirectory);
            Assert.IsTrue(pick.IsEnabled);
        }
        f.WaitForSave();
        Assert.AreEqual(new AppSettingsData(ThemePreference.Light, f.Folder), f.Store.Load());

        f.Picker.Error = null; // 次に開けたら、取り消しても案内を消す
        Click(pick);
        Assert.AreEqual(Visibility.Collapsed, hint.Visibility);

        f.Picker.Error = errors[0];
        Click(pick);
        f.Ui.CloseOverlay();
        f.Refresh();
        f.OpenSettings();
        Assert.AreEqual(Visibility.Collapsed, f.Window.OverlayRecordingFolderHintForTests!.Visibility);

        // 想定していない例外は隠さない。
        f.Picker.Error = new NotImplementedException();
        Assert.ThrowsExactly<NotImplementedException>(() => Click(f.Window.OverlayPickRecordingFolderButtonForTests!));
    });

    [TestMethod]
    public void PowerNotificationFailureExplainsWhyRecordingCannotStart() => StaTestRunner.Run(() =>
    {
        const string reason = "スリープと復帰の通知を登録できていないため、録音を始められません。下の［再登録］を押してください。";
        using var f = new Fixture(folderSet: true);
        f.Start(AppMode.Sending);
        Click(f.Record);
        f.Ui.SetPowerNotificationRegistrationFailed("登録失敗");
        f.Refresh();
        Assert.AreEqual("録音だけを止めます。ほかの出力設定は変更しません。", f.Record.ToolTip);
        Click(f.Record); // 進行中の録音は止められる
        f.WaitFor(() => f.S is { IsRecording: false, IsStoppingRecording: false }, "録音の終了");
        f.Refresh();
        AssertDisabledWithReason(f.Record, reason);
        ApplySnapshotOf(f.Window)(f.S with { RecordingDirectory = null });
        AssertDisabledWithReason(f.Record, reason); // 先に直す必要があるものを伝える

        f.Ui.SetPowerNotificationRegistered();
        f.Refresh();
        Assert.IsTrue(f.Record.IsEnabled);
        Assert.DoesNotContain("再登録", AutomationProperties.GetHelpText(f.Record));
    });

    [TestMethod]
    public void SuspendHidesRecordButtonUntilStartedAgain() => StaTestRunner.Run(() =>
    {
        using var f = new Fixture(folderSet: true);
        f.Start(AppMode.Sending);
        foreach (int message in new[] { PowerNotificationBridge.PbtApmSuspend, PowerNotificationBridge.PbtApmResumeAutomatic })
        {
            Assert.IsTrue(f.Window.PowerBridgeForTests.HandleWindowMessage(PowerNotificationBridge.WmPowerBroadcast, message));
            f.Refresh(); // 停止の完了を待つ間も、押せない録音ボタンを残さない
            Assert.AreEqual(Visibility.Collapsed, f.Record.Visibility);
            f.WaitFor(() => !f.S.IsStopping, "スリープによる停止");
            f.Refresh();
            Assert.AreEqual(Visibility.Collapsed, f.Record.Visibility);
        }
        f.Start(AppMode.Sending);
        Assert.IsTrue(f.Record.IsEnabled);
    });

    [TestMethod]
    public void ShutdownExplainsWhyRecordingCannotStart() => StaTestRunner.Run(() =>
    {
        using var f = new Fixture(folderSet: true);
        f.Start(AppMode.Sending);
        f.Ui.SetPowerNotificationRegistrationFailed("登録失敗"); // 終了中は、再登録を勧めない
        f.Window.StopPollingForShutdown();
        f.Refresh();
        Assert.AreEqual(AppMode.Sending, f.S.Mode);
        AssertDisabledWithReason(f.Record, "アプリを終了しているため、録音を始められません。");
    });

    // テストのウィンドウが前面になれない環境では、論理フォーカスだけを確かめる。
    [TestMethod]
    public void KeyboardFocusReturnsAfterStoppingUnlessUserMovedOn() => StaTestRunner.Run(() =>
    {
        using var f = new Fixture(folderSet: true);
        Action<AppSnapshot> apply = ApplySnapshotOf(f.Window);
        f.ShowOffscreen();
        f.Start(AppMode.Sending);
        AppSnapshot idle = f.S;
        AppSnapshot recording = idle with { IsRecording = true, CanStartRecording = false, CanStopRecording = true };
        AppSnapshot stopping = idle with { IsStoppingRecording = true, CanStartRecording = false };
        AppSnapshot blocked = idle with { CanStartRecording = false };
        Button stopSend = f.Window.StopSendButtonForTests, stopAll = f.Window.StopAllButtonForTests;
        IInputElement? Focused() => Keyboard.FocusedElement ?? FocusManager.GetFocusedElement(f.Window);
        void Apply(AppSnapshot snap)
        {
            apply(snap);
            StaTestRunner.PumpDispatcher();
        }

        f.StartRecord.Focus();
        bool active = f.StartRecord.IsKeyboardFocused;
        Apply(recording);
        Assert.AreSame(f.StopRecord, Focused());
        Apply(stopping); // 仕上げ中は待つ。続けて押したキーで送信を止めないよう、送信の停止ボタンへは移さない
        Assert.AreNotSame(stopSend, Focused());
        Assert.AreNotSame(stopAll, Focused());
        if (active) Assert.IsFalse(f.StopRecord.IsKeyboardFocused);
        Apply(idle);
        Assert.AreSame(f.StartRecord, Focused());

        Apply(recording);
        Apply(idle); // 仕上げ中の表示を挟まずに終わった場合
        Assert.AreSame(f.StartRecord, Focused());

        // 開始できない理由を出している間は待ち、始められるようになれば戻る。
        Apply(blocked);
        Assert.AreNotSame(stopSend, Focused());
        Apply(idle);
        Assert.AreSame(f.StartRecord, Focused());

        // 録音の後に始められなければ、使える停止ボタンへ移る。
        Apply(recording);
        Apply(stopping);
        Apply(blocked);
        Assert.AreSame(stopSend, Focused());
        Apply(recording);
        f.StopRecord.Focus();
        Apply(blocked with { Mode = AppMode.Checking });
        Assert.AreSame(stopAll, Focused());

        // ほかのボタンへ移っていれば、そのままにする。
        Apply(recording);
        f.StopRecord.Focus();
        Apply(stopping);
        stopSend.Focus();
        Apply(idle);
        Assert.AreSame(stopSend, Focused());
        Console.WriteLine($"実際のキーボードフォーカスで確認: {active}");
    });

    [TestMethod]
    public void HeaderAndSettingsFitNarrowWindowAndLargeText() => StaTestRunner.Run(() =>
    {
        using var f = new Fixture(folderSet: true);
        string longFolder = Path.Combine(f.Folder, string.Concat(Enumerable.Repeat("長い名前のフォルダ", 8)));
        string? shots = Environment.GetEnvironmentVariable(ScreenshotEnvVar);
        foreach (AppMode mode in new[] { AppMode.Checking, AppMode.Sending })
        {
            f.Ui.SetRecordingDirectory(f.Folder);
            f.Start(mode);
            foreach (bool recording in new[] { false, true })
            {
                if (recording) Click(f.Record);
                foreach (AppThemeMode theme in new[] { AppThemeMode.Light, AppThemeMode.Dark, AppThemeMode.HighContrast })
                foreach (double scale in new[] { 1.0, 2.0 })
                foreach ((double width, double height) in new[] { (540.0, 600.0), (1280.0, 780.0) })
                {
                    string where = $"{mode}-{(recording ? "rec" : "idle")}-{theme}-{scale}-{width}";
                    f.Window.ApplyTheme(theme, scale);
                    StaTestRunner.RunInOffscreenHost(f.Window, width, height, (host, relayout) =>
                    {
                        f.Window.UpdateResponsiveHeaderPlacement(width);
                        relayout(width, height);
                        Rect stop = Bounds(f.Window.StopAllButtonForTests, host);
                        AssertInside(stop, width, height, where);
                        // 文字が大きいときの操作列は縦に送れる。送った先で全体が見えることを確かめる。
                        f.Record.BringIntoView();
                        relayout(width, height);
                        Rect record = Bounds(f.Record, host);
                        AssertInside(record, width, height, where);
                        AssertVisibleInScroller(f.Record, f.Window.HeaderOverflowScrollViewerForTests, where);
                        Assert.AreEqual(stop, Bounds(f.Window.StopAllButtonForTests, host), where);
                        var others = new List<FrameworkElement>
                        {
                            f.Window.StopAllButtonForTests, f.Window.StopSendButtonForTests,
                            f.Window.StartSendButtonForTests, f.Window.StatusTextBlockForTests
                        };
                        if (recording) others.Add(f.Badge);
                        foreach (FrameworkElement other in others.Where(o => o.Visibility == Visibility.Visible))
                        {
                            Rect overlap = Rect.Intersect(record, Bounds(other, host));
                            Assert.IsTrue(overlap.IsEmpty || overlap.Width < 0.5 || overlap.Height < 0.5, $"{where}: {other.Name}と重なる");
                        }
                        if (recording)
                            Assert.IsLessThanOrEqualTo(width, Bounds(f.Badge, host).Right, where);
                    });
                    if (shots is not null)
                        StaTestRunner.RenderWindowOffscreen(f.Window, width, height, shots, $"recording-{where}.png");
                }
            }
            f.StopAll();
        }

        f.Ui.SetRecordingDirectory(longFolder);
        foreach (AppThemeMode theme in new[] { AppThemeMode.Light, AppThemeMode.Dark, AppThemeMode.HighContrast })
        foreach ((double width, double scale) in new[] { (540.0, 2.0), (1280.0, 1.0) })
        {
            f.Window.ApplyTheme(theme, scale);
            f.OpenSettings();
            StaTestRunner.RunInOffscreenHost(f.Window, width, 780, (host, _) =>
            {
                TextBlock path = f.Window.OverlayRecordingFolderTextForTests!;
                Assert.AreEqual(TextWrapping.Wrap, path.TextWrapping);
                Assert.IsGreaterThan(path.FontSize * 2, path.ActualHeight, "長いパスが折り返されていません");
                foreach (FrameworkElement element in new FrameworkElement[]
                    { path, f.Window.OverlayPickRecordingFolderButtonForTests!, f.Window.OverlayClearRecordingFolderButtonForTests! })
                {
                    Rect bounds = Bounds(element, host);
                    Assert.IsTrue(bounds is { Left: >= 0, Width: > 0 } && bounds.Right <= width, $"{theme}-{scale}: {bounds}");
                }
                f.Window.OverlayClearRecordingFolderButtonForTests!.BringIntoView();
            });
            if (shots is not null)
                StaTestRunner.RenderWindowOffscreen(f.Window, width, 780, shots, $"recording-settings-{theme}-{scale}.png");
            f.Ui.CloseOverlay();
            f.Refresh();
        }
    });

    [TestMethod]
    public void HeaderControlsNeverOverlapWhileResizing() => StaTestRunner.Run(() =>
    {
        using var f = new Fixture(folderSet: true);
        f.Start(AppMode.Checking); // 状態の文字が最も長い
        Click(f.Record);
        f.Window.ApplyTheme(AppThemeMode.Light);
        StaTestRunner.RunInOffscreenHost(f.Window, 1280, 780, (host, relayout) =>
        {
            FrameworkElement[] controls =
            [
                f.Window.StatusTextBlockForTests, f.Badge, (FrameworkElement)f.Window.FindName("PresetPickerButton"),
                (FrameworkElement)f.Window.FindName("PresetSaveMenuButton"), (FrameworkElement)f.Window.FindName("SettingsButton"),
                f.Record, f.Window.StartSendButtonForTests, f.Window.StopAllButtonForTests
            ];
            for (double width = 1400; width >= 540; width -= 20)
            {
                f.Window.UpdateResponsiveHeaderPlacement(width);
                relayout(width, 780);
                Rect[] bounds = [.. controls.Select(c => Bounds(c, host))];
                for (int i = 0; i < bounds.Length; i++)
                {
                    AssertInside(bounds[i], width, 780, $"{width}: {controls[i].Name}");
                    for (int j = 0; j < i; j++)
                    {
                        Rect overlap = Rect.Intersect(bounds[i], bounds[j]);
                        Assert.IsTrue(overlap.IsEmpty || overlap.Width < 0.5 || overlap.Height < 0.5,
                            $"{width}: {controls[i].Name}と{controls[j].Name}が重なる");
                    }
                }
            }
        });
    });

    private static Rect Bounds(FrameworkElement element, Visual host) =>
        element.TransformToAncestor(host).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));

    private static void AssertInside(Rect bounds, double width, double height, string where) =>
        Assert.IsTrue(bounds is { Left: >= 0, Top: >= 0, Width: > 0, Height: > 0 } &&
            bounds.Right <= width && bounds.Bottom <= height, $"{where}: {bounds}");

    private static void AssertVisibleInScroller(FrameworkElement element, ScrollViewer scroller, string where)
    {
        if (!element.IsDescendantOf(scroller)) return;
        Rect bounds = Bounds(element, scroller);
        Assert.IsTrue(bounds.Top >= -0.5 && bounds.Bottom <= scroller.ActualHeight + 0.5,
            $"{where}: 操作列の中で切れています {bounds} / {scroller.ActualHeight}");
    }

    [TestMethod]
    public void DemoRecordsOnlyIntoTemporaryFolder() => StaTestRunner.Run(() =>
    {
        string temp;
        using (var demo = new DemoRuntime(populateMockLayout: true, autoFeedAudio: true))
        {
            temp = demo.TempRootDirForTests;
            var window = new MainWindow(demo.Controller, isDemoMode: true, ownsController: false,
                onShutdownRequestedAsync: null, settingsStore: demo.SettingsStore, folderPicker: demo.FolderPicker);
            window.StopPollingForTests();
            Assert.IsNull(demo.Controller.GetSnapshot().RecordingDirectory);
            demo.Controller.OpenSettingsOverlay();
            window.ForceApplySnapshotForTests();
            Assert.AreEqual(Unset, window.OverlayRecordingFolderTextForTests!.Text);
            Click(window.OverlayPickRecordingFolderButtonForTests!);
            Assert.StartsWith(temp, demo.Controller.GetSnapshot().RecordingDirectory!);
            Assert.DoesNotContain(temp, window.OverlayRecordingFolderTextForTests!.Text);
            Assert.Contains("一時フォルダ", window.OverlayRecordingFolderTextForTests!.Text);
            window.Close();
        }
        Assert.IsFalse(Directory.Exists(temp));

        // 選択役を渡さない見本モードでは、Windowsのダイアログを開かない。
        using var plain = new DemoRuntime(populateMockLayout: false, autoFeedAudio: false);
        var bare = new MainWindow(plain.Controller, isDemoMode: true, ownsController: false);
        bare.StopPollingForTests();
        plain.Controller.OpenSettingsOverlay();
        bare.ForceApplySnapshotForTests();
        Click(bare.OverlayPickRecordingFolderButtonForTests!);
        Assert.IsNull(plain.Controller.GetSnapshot().RecordingDirectory);
        bare.Close();
    });
}
