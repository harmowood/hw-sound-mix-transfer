using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using HwSoundMix.App.Controls;
using HwSoundMix.App.Core;
using HwSoundMix.App.Demo;
using HwSoundMix.App.Input;
using HwSoundMix.App.Theme;
using HwSoundMix.Capture;

namespace HwSoundMix.App;

public partial class MainWindow : Window
{
    private readonly AppController controller;
    private readonly bool isDemoMode;
    private readonly bool ownsController;
    private readonly Func<Task>? onShutdownRequestedAsync;
    private readonly IAppSettingsStore settingsStore;
    private readonly AppSettingsSaveQueue settingsSaveQueue;
    private readonly ISystemThemeReader systemThemeReader;
    private readonly ISystemSettingsLauncher systemSettingsLauncher;
    private readonly DispatcherTimer pollTimer;
    private readonly PowerNotificationBridge powerBridge;

    private readonly Dictionary<int, SourceHeaderControl> sourceHeaders = [];
    private readonly Dictionary<int, DestinationHeaderControl> destHeaders = [];
    private readonly Dictionary<(int SourceId, int DestId), TableCellControl> cellControls = [];

    private int[] currentSourceIds = [];
    private int[] currentDestIds = [];
    private AppSnapshot? lastSnapshot;
    private OverlaySnapshot? lastRenderedOverlay;

    private readonly Dictionary<string, Button> overlayCandidateButtons = [];
    private Button? overlayAutoReduceButton;
    private readonly Dictionary<ThemePreference, RadioButton> overlayThemeButtons = [];
    private Border? overlayThemeErrorBanner;
    private TextBlock? overlayThemeErrorText;
    private TextBlock? overlayHighContrastNote;
    private Border? overlayEarOverlapAdvisory;
    private TextBlock? overlayEarOverlapAdvisoryText;
    private Button? overlayOpenVolumeMixerButton;
    private TextBlock? overlayEarOverlapErrorText;
    private Border? overlayPreviewNoticeBanner;
    private TextBlock? overlayPreviewNoticeText;
    private bool earOverlapDismissedForCurrentSession;
    private string? volumeMixerLaunchErrorNotice;
    private bool? lastPreviewButtonIsStop;

    internal const string VolumeMixerOpenFailedMessage =
        "Windowsの音量ミキサーを開けませんでした。設定 → システム → サウンド → 音量ミキサー を開いてください。";

    private ThemePreference currentThemePreference;
    private AppThemeMode currentEffectiveTheme;
    private double lastAppliedTextScale = 1.0;
    private bool lastKnownSystemHighContrast;
    private string? themeSaveErrorNotice;
    private long latestThemeSaveGeneration;
    private bool updatingThemeRadioControls;

    // In-window SaveAs overlay (avoids modal ShowDialog so StopAll remains clickable)
    private bool isSaveAsOverlayOpen;
    private TextBox? saveAsInputBox;
    private Button? saveAsConfirmButton;
    private FocusTarget preSaveAsFocus = new(FocusArea.AddSourceButton);

    // Remembered table focus for single-stop Tab entry
    private FocusTarget lastTableFocus = new(FocusArea.AddSourceButton);

    private bool modeActionsInWrapPanel;
    private bool headerControlsInOverflowRow;
    private bool isMinimized;
    private bool closed;
    private bool shutdownCompleted;
    private bool syncingScrollFromBody;

    internal AppController Controller => controller;
    internal PowerNotificationBridge PowerBridgeForTests => powerBridge;
    internal Button RetryPowerRegisterButtonForTests => RetryPowerRegisterButton;
    internal TextBlock FooterNoticeTextForTests => FooterNoticeText;
    internal bool AllowFocusSyncForTests { get; set; }
    internal bool IsSaveAsOverlayOpen => isSaveAsOverlayOpen;
    internal TextBox? SaveAsInputBoxForTests => saveAsInputBox;
    internal Button? SaveAsConfirmButtonForTests => saveAsConfirmButton;
    internal Button? OverlayAutoReduceButtonForTests => overlayAutoReduceButton;
    internal IReadOnlyDictionary<ThemePreference, RadioButton> OverlayThemeButtonsForTests => overlayThemeButtons;
    internal TextBlock? OverlayHighContrastNoteForTests => overlayHighContrastNote;
    internal Border? OverlayThemeErrorBannerForTests => overlayThemeErrorBanner;
    internal TextBlock? OverlayThemeErrorTextForTests => overlayThemeErrorText;
    internal Border InfoStripBannerForTests => InfoStripBanner;
    internal TextBlock DemoBadgeTextForTests => DemoBadgeText;
    internal TextBlock PlaceholderBannerTextForTests => PlaceholderBannerText;
    internal ScrollViewer BannerScrollViewerForTests => BannerScrollViewer;
    internal ScrollViewer EarOverlapScrollViewerForTests => EarOverlapScrollViewer;
    internal ScrollViewer BodyScrollViewerForTests => BodyScrollViewer;
    internal Grid TableFrameContainerForTests => TableFrameContainer;
    internal Border StatusGuidanceBannerForTests => StatusGuidanceBanner;
    internal TextBlock StatusGuidanceTextForTests => StatusGuidanceText;
    internal Button PreviewMeterButtonForTests => PreviewMeterButton;
    internal Button StartCheckButtonForTests => StartCheckButton;
    internal Button StartSendButtonForTests => StartSendButton;
    internal Button StopSendButtonForTests => StopSendButton;
    internal Button StopAllButtonForTests => StopAllButton;
    internal TextBlock StatusTextBlockForTests => StatusTextBlock;
    internal ContentPresenter StatusIconHostForTests => StatusIconHost;
    internal ScrollViewer HeaderOverflowScrollViewerForTests => HeaderOverflowScrollViewer;
    internal ScrollViewer DestHeaderScrollViewerForTests => DestHeaderScrollViewer;
    internal Border HeadphoneBannerForTests => HeadphoneBanner;
    internal Border EarOverlapBannerForTests => EarOverlapBanner;
    internal TextBlock EarOverlapBannerTextForTests => EarOverlapBannerText;
    internal TextBlock EarOverlapLaunchErrorTextForTests => EarOverlapLaunchErrorText;
    internal Button OpenVolumeMixerButtonForTests => OpenVolumeMixerButton;
    internal Button DismissEarOverlapButtonForTests => DismissEarOverlapButton;
    internal Border? OverlayEarOverlapAdvisoryForTests => overlayEarOverlapAdvisory;
    internal TextBlock? OverlayEarOverlapAdvisoryTextForTests => overlayEarOverlapAdvisoryText;
    internal Button? OverlayOpenVolumeMixerButtonForTests => overlayOpenVolumeMixerButton;
    internal TextBlock? OverlayEarOverlapErrorTextForTests => overlayEarOverlapErrorText;
    internal UIElement? LastOverlayTabTargetForTests { get; private set; }
    internal Border? OverlayPreviewNoticeBannerForTests => overlayPreviewNoticeBanner;
    internal TextBlock? OverlayPreviewNoticeTextForTests => overlayPreviewNoticeText;
    internal ThemePreference CurrentThemePreference => currentThemePreference;
    internal AppThemeMode CurrentEffectiveTheme => currentEffectiveTheme;
    internal string? ThemeSaveErrorNoticeForTests => themeSaveErrorNotice;
    internal int ThemeApplyCountForTests { get; private set; }
    internal string LastPoliteAnnouncementForTests { get; private set; } = string.Empty;
    internal string LastAssertiveAnnouncementForTests { get; private set; } = string.Empty;
    internal int PoliteAnnouncementCountForTests { get; private set; }
    internal int AssertiveAnnouncementCountForTests { get; private set; }
    internal UIElement? LastRegionTabTargetForTests { get; private set; }

    internal static double ComputeEffectiveMinHeight(double workAreaHeight) =>
        double.IsFinite(workAreaHeight) && workAreaHeight > 0
            ? Math.Min(600, workAreaHeight)
            : 600;

    internal void ApplyWorkAreaHeight(double workAreaHeight)
    {
        MinHeight = ComputeEffectiveMinHeight(workAreaHeight);
        if (workAreaHeight > 0 && Height > workAreaHeight)
            Height = workAreaHeight;
    }

    public MainWindow(
        AppController controller,
        bool isDemoMode = false,
        bool ownsController = true,
        Func<Task>? onShutdownRequestedAsync = null)
        : this(controller, isDemoMode, ownsController, onShutdownRequestedAsync, powerNotificationRegistrar: null)
    {
    }

    internal MainWindow(
        AppController controller,
        bool isDemoMode,
        bool ownsController,
        Func<Task>? onShutdownRequestedAsync,
        IPowerNotificationRegistrar? powerNotificationRegistrar = null,
        IAppSettingsStore? settingsStore = null,
        ThemePreference? initialThemePreference = null,
        ISystemThemeReader? systemThemeReader = null,
        ISystemSettingsLauncher? systemSettingsLauncher = null,
        IFolderPicker? folderPicker = null)
    {
        this.controller = controller ?? throw new ArgumentNullException(nameof(controller));
        this.isDemoMode = isDemoMode;
        this.ownsController = ownsController;
        this.onShutdownRequestedAsync = onShutdownRequestedAsync;
        this.settingsStore = settingsStore ?? new InMemoryAppSettingsStore();
        settingsSaveQueue = new AppSettingsSaveQueue(this.settingsStore, OnSettingsSaveCompleted);
        this.systemThemeReader = systemThemeReader ?? WindowsSystemThemeReader.Instance;
        this.systemSettingsLauncher = systemSettingsLauncher ?? WindowsSystemSettingsLauncher.Instance;
        // 見本モードでは、渡されない限りフォルダを選ばせない。利用者のフォルダへ書かないため。
        this.folderPicker = folderPicker ?? (isDemoMode ? null : WindowsFolderPicker.Instance);
        AppSettingsData loaded = this.settingsStore.Load();
        currentThemePreference = initialThemePreference ?? loaded.Theme;
        this.controller.SetRecordingDirectory(loaded.RecordingDirectory);
        lastKnownSystemHighContrast = this.systemThemeReader.IsHighContrast;
        lastAppliedTextScale = this.systemThemeReader.TextScaleFactor;
        powerBridge = new PowerNotificationBridge(
            this.controller,
            powerNotificationRegistrar ?? new WindowsPowerNotificationRegistrar());

        InitializeComponent();
        ApplyWorkAreaHeight(SystemParameters.WorkArea.Height);

        if (Application.Current is null || !Application.Current.Resources.Contains("BgBrush"))
            currentEffectiveTheme = ThemeManager.Apply(Resources, currentThemePreference, this.systemThemeReader);
        else
            currentEffectiveTheme = ThemeManager.ResolveEffectiveTheme(currentThemePreference, this.systemThemeReader);

        InitializeStaticButtonVisuals();
        WireFocusTracking();

        SizeChanged += (_, _) =>
        {
            UpdateResponsiveHeaderPlacement(ActualWidth);
            UpdateBannerScrollMaxHeight();
            UpdateColumnWidths();
            UpdateTableCornerClip();
        };
        TableOuterBorder.SizeChanged += (_, _) => UpdateTableCornerClip();
        StateChanged += OnWindowStateChanged;
        PreviewKeyDown += OnWindowPreviewKeyDown;
        PreviewTextInput += OnWindowPreviewTextInput;
        SourceInitialized += OnWindowSourceInitialized;
        Closing += OnWindowClosing;
        Closed += OnWindowClosed;

        controller.RefreshPresetNames();
        ApplySnapshot(controller.GetSnapshot());

        pollTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(50)
        };
        pollTimer.Tick += OnPollTick;
        pollTimer.Start();
    }

    internal void StopPollingForTests() => pollTimer.Stop();
    internal void StopPollingForShutdown()
    {
        pollTimer.Stop();
        powerBridge.Dispose();
    }

    private void OnRetryPowerRegisterClick(object sender, RoutedEventArgs e)
    {
        RetryPowerNotificationRegistration();
    }

    internal bool RetryPowerNotificationRegistration()
    {
        bool ok = powerBridge.RetryRegister();
        ApplySnapshot(controller.GetSnapshot());
        return ok;
    }

    private void OnWindowSourceInitialized(object? sender, EventArgs e)
    {
        nint hwnd = new WindowInteropHelper(this).Handle;
        HwndSource? source = HwndSource.FromHwnd(hwnd);
        powerBridge.Attach(hwnd, source);
        ApplySnapshot(controller.GetSnapshot());
    }

    internal void ApplyTheme(AppThemeMode themeMode, double textScaleFactor = 1.0)
    {
        if (themeMode is AppThemeMode.System or AppThemeMode.Light or AppThemeMode.Dark)
        {
            currentThemePreference = themeMode switch
            {
                AppThemeMode.Light => ThemePreference.Light,
                AppThemeMode.Dark => ThemePreference.Dark,
                _ => ThemePreference.System
            };
        }

        if (Application.Current is not null)
            ThemeManager.Apply(Application.Current.Resources, themeMode, textScaleFactor);
        ThemeManager.Apply(Resources, themeMode, textScaleFactor);
        currentEffectiveTheme = ThemeManager.ResolveEffectiveTheme(themeMode);
        lastAppliedTextScale = textScaleFactor;
        UpdateSettingsThemeControlsInPlace();
        RefreshThemeMetrics(rebuildOverlay: true);
    }

    internal void SelectThemePreference(ThemePreference preference, bool focusOption = false)
    {
        currentThemePreference = preference;
        ApplyEffectiveThemeFromState(textScaleOverride: null);

        if (focusOption && overlayThemeButtons.TryGetValue(preference, out RadioButton? rb))
        {
            controller.SetFocus(new FocusTarget(FocusArea.OverlayThemeGroup));
            if (IsActive || IsKeyboardFocusWithin || AllowFocusSyncForTests)
                rb.Focus();
        }

        // Save off the UI and audio threads so slow disk I/O never delays StopAll/Ctrl+Shift+S/StopSend.
        SaveSettings();
    }

    internal bool WaitForSettingsSave(TimeSpan timeout) => settingsSaveQueue.WaitForIdle(timeout);

    private void OnSettingsSaveCompleted(long generation, bool succeeded)
    {
        if (closed)
            return;

        _ = Dispatcher.BeginInvoke(() => ApplySettingsSaveResult(generation, succeeded));
    }

    internal void ApplySettingsSaveResult(long generation, bool succeeded)
    {
        if (closed || generation != latestThemeSaveGeneration)
            return;

        if (succeeded)
        {
            recordingFolderSavePending = false;
            if (themeSaveErrorNotice is not null)
            {
                themeSaveErrorNotice = null;
                UpdateSettingsThemeControlsInPlace();
                if (lastSnapshot is not null)
                    UpdateFooter(lastSnapshot, lastSnapshot);
            }
        }
        else
        {
            // Keep the chosen display mode active, and notify without exposing any file path or exception details.
            themeSaveErrorNotice = recordingFolderSavePending
                ? "設定を保存できませんでした。次回起動時は元の設定に戻ることがあります。"
                : "表示モードを保存できませんでした。次回起動時は元の設定に戻ることがあります。";
            UpdateSettingsThemeControlsInPlace();
            if (lastSnapshot is not null)
                UpdateFooter(lastSnapshot, lastSnapshot);
            RaiseLiveAnnouncement(themeSaveErrorNotice, assertive: false);
        }
    }

    internal void HandleSystemPreferenceChanged()
    {
        bool isHC = systemThemeReader.IsHighContrast;
        double textScale = systemThemeReader.TextScaleFactor;
        AppThemeMode nextEffective = ThemeManager.ResolveEffectiveTheme(currentThemePreference, systemThemeReader);

        bool themeChanged = nextEffective != currentEffectiveTheme;
        bool hcChanged = isHC != lastKnownSystemHighContrast;
        bool scaleChanged = Math.Abs(textScale - lastAppliedTextScale) > 0.001;

        // While High Contrast is active, switching between High Contrast color schemes keeps IsHighContrast==true,
        // so always re-apply brushes to refresh OS system colors.
        if (!themeChanged && !hcChanged && !scaleChanged && !isHC)
            return;

        ApplyEffectiveThemeFromState(textScaleOverride: textScale);
    }

    private void ApplyEffectiveThemeFromState(double? textScaleOverride)
    {
        bool isHC = systemThemeReader.IsHighContrast;
        double scale = textScaleOverride ?? systemThemeReader.TextScaleFactor;
        bool scaleChanged = Math.Abs(scale - lastAppliedTextScale) > 0.001;

        AppThemeMode effective = ThemeManager.ResolveEffectiveTheme(currentThemePreference, systemThemeReader);
        if (Application.Current is not null)
            effective = ThemeManager.Apply(Application.Current.Resources, currentThemePreference, systemThemeReader, scale);
        if (Application.Current is null || Resources.Contains("BgBrush"))
            effective = ThemeManager.Apply(Resources, currentThemePreference, systemThemeReader, scale);

        currentEffectiveTheme = effective;
        lastKnownSystemHighContrast = isHC;
        lastAppliedTextScale = scale;
        ThemeApplyCountForTests++;

        UpdateSettingsThemeControlsInPlace();
        RefreshThemeMetrics(rebuildOverlay: scaleChanged);
    }

    internal void RefreshThemeMetrics(bool rebuildOverlay = true)
    {
        if (TryFindResource("SourceHeaderWidth") is double srcW)
            SourceHeaderColDef.Width = new GridLength(srcW);

        UpdateResponsiveHeaderPlacement(ActualWidth > 0 ? ActualWidth : Width);
        UpdateBannerScrollMaxHeight();
        SyncRowAndHeaderHeights();
        UpdateColumnWidths();
        if (rebuildOverlay && lastSnapshot is not null)
        {
            lastRenderedOverlay = null;
            ApplySnapshot(lastSnapshot);
        }
    }

    internal void ForceApplySnapshotForTests()
    {
        ApplySnapshot(controller.GetSnapshot());
    }

    private void WireFocusTracking()
    {
        AddSourceButton.GotKeyboardFocus += (_, _) =>
        {
            lastTableFocus = new FocusTarget(FocusArea.AddSourceButton);
            controller.SetFocus(lastTableFocus);
        };
        AddDestinationButton.GotKeyboardFocus += (_, _) =>
        {
            lastTableFocus = new FocusTarget(FocusArea.AddDestinationButton);
            controller.SetFocus(lastTableFocus);
        };
        StopSendButton.GotKeyboardFocus += (_, _) => controller.SetFocus(new FocusTarget(FocusArea.StopSendingButton));
        StopAllButton.GotKeyboardFocus += (_, _) => controller.SetFocus(new FocusTarget(FocusArea.StopAllButton));
        OverlayRefreshButton.GotKeyboardFocus += (_, _) => controller.SetFocus(new FocusTarget(FocusArea.OverlayRefreshButton));
        OverlayCloseButton.GotKeyboardFocus += (_, _) => controller.SetFocus(new FocusTarget(FocusArea.OverlayCloseButton));
        ErrorReturnToStoppedButton.GotKeyboardFocus += (_, _) =>
        {
            controller.SetFocus(new FocusTarget(FocusArea.ReturnToStoppedButton));
            ErrorReturnToStoppedButton.BringIntoView();
        };
        DismissHeadphoneButton.GotKeyboardFocus += (_, _) => DismissHeadphoneButton.BringIntoView();
        OpenVolumeMixerButton.GotKeyboardFocus += (_, _) => OpenVolumeMixerButton.BringIntoView();
        DismissEarOverlapButton.GotKeyboardFocus += (_, _) => DismissEarOverlapButton.BringIntoView();
        PresetPickerButton.GotKeyboardFocus += (_, _) => PresetPickerButton.BringIntoView();
        PresetSaveMenuButton.GotKeyboardFocus += (_, _) => PresetSaveMenuButton.BringIntoView();
        SettingsButton.GotKeyboardFocus += (_, _) => SettingsButton.BringIntoView();
        PreviewMeterButton.GotKeyboardFocus += (_, _) => PreviewMeterButton.BringIntoView();
        StartCheckButton.GotKeyboardFocus += (_, _) => StartCheckButton.BringIntoView();
        StartSendButton.GotKeyboardFocus += (_, _) => StartSendButton.BringIntoView();
        StartRecordButton.GotKeyboardFocus += (_, _) => StartRecordButton.BringIntoView();
        StopRecordButton.GotKeyboardFocus += (_, _) => StopRecordButton.BringIntoView();
        InitializeRecordTouchGuard();
    }

    private void InitializeStaticButtonVisuals()
    {
        SetIconButtonContent(StopAllButton, Icons.StopSquare, "すべて停止", filled: true);
        SetIconButtonContent(StopSendButton, Icons.StopSquare, "送信を停止", filled: true);
        SetIconButtonContent(StartRecordButton, Icons.RecordDot, "録音を開始", filled: true);
        SetIconButtonContent(StartSendButton, Icons.PlayTriangle, "送信を開始", filled: true);
        SetIconButtonContent(StartCheckButton, Icons.Headphones, "モニター出力で確認", filled: false);
        AutomationProperties.SetName(StartCheckButton, "モニター出力で確認");
        PopulateEarOverlapAdvisoryText(EarOverlapBannerText);
        SetIconButtonContent(PreviewMeterButton, Icons.StatusPreview, "入力メーターを開始", filled: false);
        AutomationProperties.SetName(PreviewMeterButton, "入力メーターを開始");
        lastPreviewButtonIsStop = false;
        SetIconButtonContent(SettingsButton, Icons.SettingsSliders, "設定", filled: false);
        SetIconButtonContent(AddSourceButton, Icons.Plus, "音源", filled: false);
        SetIconButtonContent(AddDestinationButton, Icons.Plus, "仮想マイク", filled: false);
        SetIconButtonContent(UndoButton, Icons.UndoArrow, "元に戻す", filled: false);

        ErrorIconHost.Content = Icons.CreateResourceBound(Icons.WarningTriangle, "MuteBrush", "IconSizeMedium");
        FooterWarningIconHost.Content = Icons.CreateResourceBound(Icons.WarningTriangle, "WarnBrush", "IconSizeMedium");
        FooterListenIconHost.Content = Icons.CreateResourceBound(Icons.Headphones, "EarBrush", "IconSizeMedium");

        UpdateSaveMenuButtonVisual();
        UpdatePresetPickerVisual(null);

        if (TryFindResource("SourceHeaderWidth") is double srcW)
            SourceHeaderColDef.Width = new GridLength(srcW);
    }

    private static void SetIconButtonContent(Button button, Geometry icon, string text, bool filled)
    {
        var sp = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        sp.Children.Add(Icons.Create(icon, "IconSizeSmall", filled));
        sp.Children.Add(new TextBlock
        {
            Text = text,
            Margin = new Thickness(7, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        button.Content = sp;
    }

    private void UpdateSaveMenuButtonVisual()
    {
        var sp = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        sp.Children.Add(Icons.Create(Icons.SaveDisk, "IconSizeSmall"));
        sp.Children.Add(new TextBlock
        {
            Text = "保存",
            Margin = new Thickness(7, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        sp.Children.Add(Icons.Create(Icons.ChevronDown, "IconSizeChevron"));
        PresetSaveMenuButton.Content = sp;
    }

    private void UpdatePresetPickerVisual(string? presetName)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var label = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(presetName) ? "（未選択）" : presetName,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        Grid.SetColumn(label, 0);
        grid.Children.Add(label);

        Viewbox chevron = Icons.Create(Icons.ChevronDown, "IconSizeChevron");
        chevron.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(chevron, 1);
        grid.Children.Add(chevron);

        PresetPickerButton.Content = grid;
    }

    internal void UpdateResponsiveHeaderPlacement(double totalWidth)
    {
        double effectiveWidth = totalWidth > 0 ? totalWidth : Width;
        if (effectiveWidth <= 0 || double.IsNaN(effectiveWidth))
            return;

        double textScale = TryFindResource("TextScaleFactor") is double s ? s : 1.0;
        double headerPadding = HeaderBar.Padding.Left + HeaderBar.Padding.Right;
        double usableWidth = Math.Max(0.0, effectiveWidth - headerPadding);

        static double MeasureWidth(FrameworkElement element)
        {
            if (element.Visibility != Visibility.Visible)
                return 0.0;
            element.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return element.DesiredSize.Width;
        }

        StatusBadgePanel.MaxWidth = double.PositiveInfinity;
        double statusWidth = MeasureWidth(StatusBadgePanel);
        double recordingBadgeWidth = MeasureWidth(RecordingStatusBadge);
        double statusDividerWidth = MeasureWidth(StatusPresetDivider);
        double presetGroupWidth = MeasureWidth(PresetPickerGroup);
        double saveBtnWidth = MeasureWidth(PresetSaveMenuButton);
        double leftNaturalWidth = statusWidth + recordingBadgeWidth + statusDividerWidth + presetGroupWidth + saveBtnWidth;

        double modeActionsWidth =
            MeasureWidth(SettingsButton) +
            MeasureWidth(PreviewMeterButton) +
            MeasureWidth(StartCheckButton) +
            MeasureWidth(StartRecordButton) +
            MeasureWidth(StopRecordButton) +
            MeasureWidth(StartSendButton);

        double stopOnlyWidth =
            MeasureWidth(StopSendButton) +
            MeasureWidth(StopDivider) +
            MeasureWidth(StopAllButton) +
            StopAllPinnedPanel.Margin.Left +
            StopAllPinnedPanel.Margin.Right;

        // Keep Settings/Preview/Check/Send on the right side when everything fits on one row with comfortable breathing room.
        const double safetyGap = 16.0;
        double singleRowRequired = leftNaturalWidth + modeActionsWidth + stopOnlyWidth + safetyGap;
        bool shouldWrap = singleRowRequired > usableWidth;

        if (shouldWrap != modeActionsInWrapPanel)
        {
            modeActionsInWrapPanel = shouldWrap;
            Button[] buttons = [SettingsButton, PreviewMeterButton, StartCheckButton, StartRecordButton, StopRecordButton, StartSendButton];

            if (shouldWrap)
            {
                foreach (Button b in buttons)
                {
                    RightModeActionsHost.Children.Remove(b);
                    b.Margin = new Thickness(0, 3, 8, 3);
                    HeaderControlsWrap.Children.Add(b);
                }
            }
            else
            {
                foreach (Button b in buttons)
                {
                    HeaderControlsWrap.Children.Remove(b);
                    b.Margin = ReferenceEquals(b, StartSendButton) ? new Thickness(0, 0, 4, 0) : new Thickness(0, 0, 8, 0);
                    RightModeActionsHost.Children.Add(b);
                }
            }
        }

        // If the remaining space to the left of the pinned Stop controls cannot fit the widest control or status badge cleanly,
        // pin the Stop controls on Row 0 right and move the rest to Row 1 full width.
        double minButtonWidth = Math.Max(
            Math.Max(MeasureWidth(SettingsButton), MeasureWidth(PreviewMeterButton)),
            Math.Max(Math.Max(MeasureWidth(StartCheckButton), MeasureWidth(StartSendButton)), 160.0 * textScale));
        minButtonWidth = Math.Max(minButtonWidth, Math.Max(Math.Max(MeasureWidth(StartRecordButton), MeasureWidth(StopRecordButton)), recordingBadgeWidth));
        double minSingleControlWidth = Math.Max(minButtonWidth, Math.Min(statusWidth, usableWidth));

        double remainingLeftWidth = usableWidth - stopOnlyWidth - safetyGap;
        bool shouldStackBelowStop = shouldWrap && remainingLeftWidth < minSingleControlWidth;

        if (shouldStackBelowStop != headerControlsInOverflowRow)
        {
            headerControlsInOverflowRow = shouldStackBelowStop;
            if (shouldStackBelowStop)
            {
                HeaderTopRowDock.Children.Remove(HeaderControlsWrap);
                HeaderOverflowHost.Child = HeaderControlsWrap;
                HeaderOverflowScrollViewer.Visibility = Visibility.Visible;
            }
            else
            {
                HeaderOverflowHost.Child = null;
                HeaderOverflowScrollViewer.Visibility = Visibility.Collapsed;
                HeaderTopRowDock.Children.Add(HeaderControlsWrap);
            }
        }

        // Constrain StatusBadgePanel to the actual available WrapPanel width so long status text wraps instead of clipping.
        double availableWrapWidth = headerControlsInOverflowRow
            ? Math.Max(120.0, usableWidth - SystemParameters.VerticalScrollBarWidth)
            : Math.Max(120.0, usableWidth - stopOnlyWidth - safetyGap);
        double badgeHorizontalMargin = StatusBadgePanel.Margin.Left + StatusBadgePanel.Margin.Right;
        StatusBadgePanel.MaxWidth = Math.Max(120.0, availableWrapWidth - badgeHorizontalMargin);

        UpdateBannerScrollMaxHeight();
    }

    internal void UpdateBannerScrollMaxHeight()
    {
        double totalH = ActualHeight > 0 ? ActualHeight : Height;
        if (totalH <= 0 || double.IsNaN(totalH))
            return;

        // Share the remaining height between the two scrolling panels after reserving
        // room for the pinned controls, table headings and footer at large text sizes.
        double textScale = TryFindResource("TextScaleFactor") is double ts && ts > 0 ? ts : 1.0;
        double panelLimit = headerControlsInOverflowRow
            ? Math.Max(64.0, (totalH - 260 * textScale) / 2)
            : double.PositiveInfinity;
        if (headerControlsInOverflowRow)
            HeaderOverflowScrollViewer.MaxHeight = Math.Min(panelLimit, Math.Max(56.0, totalH * 0.30));
        else
            HeaderOverflowScrollViewer.MaxHeight = double.PositiveInfinity;

        double headerH = HeaderBar.ActualHeight > 0 ? HeaderBar.ActualHeight : HeaderBar.DesiredSize.Height;
        double footerH = FooterBar.ActualHeight > 0 ? FooterBar.ActualHeight : FooterBar.DesiredSize.Height;
        double available = Math.Max(120.0, totalH - headerH - footerH);
        BannerScrollViewer.MaxHeight = Math.Min(panelLimit, Math.Max(60.0, available * 0.45));
        double idealEarOverlapHeight = Math.Round(68.0 * textScale);
        double maxEarOverlapHeight = Math.Max(56.0, Math.Floor(available * 0.22));
        EarOverlapScrollViewer.Height = Math.Min(idealEarOverlapHeight, maxEarOverlapHeight);
    }

    private void UpdateTableCornerClip()
    {
        double w = TableOuterBorder.ActualWidth;
        double h = TableOuterBorder.ActualHeight;
        if (w > 2 && h > 2)
        {
            TableOuterBorder.Clip = new RectangleGeometry(new Rect(0, 0, w, h), 10, 10);
        }
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        bool nowMin = WindowState == WindowState.Minimized;
        if (isMinimized == nowMin)
            return;

        isMinimized = nowMin;
        if (!isMinimized)
            ApplySnapshot(controller.GetSnapshot());
    }

    private void OnPollTick(object? sender, EventArgs e)
    {
        if (closed)
            return;

        controller.Poll();
        if (isMinimized)
            return;

        ApplySnapshot(controller.GetSnapshot());
    }

    private async void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (shutdownCompleted)
            return;

        pollTimer.Stop();
        powerBridge.Dispose();

        if (onShutdownRequestedAsync is not null)
        {
            // Hide immediately so window doesn't freeze, wait bounded time for StopAll + Dispose + temp cleanup, then exit!
            e.Cancel = true;
            closed = true;
            Hide();
            shutdownCompleted = true;
            await onShutdownRequestedAsync();
            return;
        }

        closed = true;
        shutdownCompleted = true;
        controller.StopAll();
        settingsSaveQueue.WaitForIdle(TimeSpan.FromMilliseconds(1500));
        if (ownsController)
        {
            Task disposeTask = Task.Run(() =>
            {
                try { controller.Dispose(); } catch { }
            });
            disposeTask.Wait(TimeSpan.FromSeconds(5));
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        closed = true;
        pollTimer.Stop();
        powerBridge.Dispose();
    }

    private void ApplySnapshot(AppSnapshot snap)
    {
        AppSnapshot? prev = lastSnapshot;
        lastSnapshot = snap;

        // If an Error occurs while SaveAs overlay is open, close SaveAs overlay immediately!
        if (isSaveAsOverlayOpen && snap.Mode == AppMode.Error)
            CloseSaveAsOverlayInternal(restoreFocus: false);

        UpdateTitle(snap, prev);
        UpdateHeader(snap, prev);
        UpdateBanners(snap, prev);
        UpdateTableStructureIfNeeded(snap);
        UpdateTableContents(snap);
        SyncRowAndHeaderHeights();
        UpdateFooter(snap, prev);
        bool overlayRebuilt = UpdateOverlay(snap, prev);
        UpdateRecordingSettingsInPlace(snap);
        AnnounceImportantTransitions(snap, prev);

        // Remember valid table focus for single-stop Tab re-entry.
        if (snap.Focus.Area is FocusArea.Cell or FocusArea.SourceHeader or FocusArea.DestinationHeader or FocusArea.AddSourceButton or FocusArea.AddDestinationButton)
            lastTableFocus = snap.Focus;

        // Sync WPF keyboard focus when controller focus changed or overlay controls were rebuilt,
        // without stealing foreground activation from other apps.
        bool focusChanged = prev is null || prev.Focus != snap.Focus;
        if ((focusChanged || overlayRebuilt) && !IsInlineRenaming && !isSaveAsOverlayOpen)
        {
            if (IsActive || IsKeyboardFocusWithin || AllowFocusSyncForTests)
                SyncWpfKeyboardFocusToSnapshot();
        }
    }

    private void UpdateTitle(AppSnapshot snap, AppSnapshot? prev)
    {
        if (prev is not null && prev.PresetName == snap.PresetName)
            return;

        string suffix = isDemoMode ? " [見本モード]" : string.Empty;
        Title = string.IsNullOrWhiteSpace(snap.PresetName)
            ? $"HW Sound Mix & Transfer{suffix}"
            : $"HW Sound Mix & Transfer ｜ {snap.PresetName}{suffix}";
    }

    internal string FormatDisplayStatusText(string statusText) =>
        isDemoMode ? $"見本・{statusText}" : statusText;

    private string BuildPreviewButtonDescription(AppSnapshot snap)
    {
        if (snap.Mode == AppMode.Preview)
        {
            return isDemoMode
                ? "見本の音量表示を止めます。実際の再生・送信はありません。"
                : "音の取り込みを止めます";
        }

        bool hasCapturableSource = snap.Sources.Any(s => s.Target.IsAssigned && !s.NeedsReselect);
        if (isDemoMode)
        {
            const string demoBase = "選んだ見本音源の音量だけを表示します。ミュート中の行も対象です。実際の再生・送信はありません。";
            return hasCapturableSource
                ? demoBase
                : $"{demoBase}［＋音源］で音源を追加するか、行で選び直してください。";
        }

        const string baseText = "選んだマイクとアプリの音量だけを表示します。再生も送信もしません。ミュート中の行も対象です。";
        if (!hasCapturableSource)
            return $"{baseText}［＋音源］で音源を追加するか、行で選び直してください。";

        bool hasCapturableMic = snap.Sources.Any(s =>
            s.Kind == SourceKind.Microphone && s.Target.IsAssigned && !s.NeedsReselect);
        return hasCapturableMic
            ? $"{baseText}マイクを使用します。Windowsに使用中と表示されることがあります。"
            : baseText;
    }

    private string BuildStartCheckDescription(AppSnapshot snap)
    {
        if (isDemoMode)
            return "確認中の表示を試せます。実際の音は出ません。";

        const string baseText = "入力の音量を表示し、選んだ再生機器で音を聴けます。相手には送りません。";
        DestinationSnapshot? ear = snap.Destinations.FirstOrDefault(d => d.Kind == DestinationKind.Ear);
        if (ear is null || (!ear.Target.IsAssigned && string.IsNullOrEmpty(ear.Target.SavedDeviceId)))
            return $"{baseText}聴くには『モニター出力』の列で［機器を選ぶ］を押してください。";
        if (!ear.Target.IsAssigned || ear.RuntimeState is CaptureState.Lost or CaptureState.Failed)
            return $"{baseText}『モニター出力』の列で［選び直す］から機器を選んでください。";
        if (ear.ColumnMuted)
            return $"{baseText}『モニター出力』の列がミュート中です。聴くにはミュートを解除してください。";
        return baseText;
    }

    private string BuildStartSendDescription() =>
        isDemoMode
            ? "送信中の表示を試せます。実際の送信はありません。"
            : "仮想マイクへの送信を始めます";

    private string BuildStopSendDescription() =>
        isDemoMode
            ? "確認中の表示に戻ります。実際の音は出ません。"
            : "モニター出力には引き続き聞こえます";

    private const string UnconfirmedInputsGuidance =
        "入力の終了を確認できません。解消しない場合はこのミキサーを終了してください";

    private string BuildStatusGuidanceText(AppSnapshot snap)
    {
        bool hasCapturableSource = snap.Sources.Any(s => s.Target.IsAssigned && !s.NeedsReselect);
        bool hasCapturableMic = snap.Sources.Any(s =>
            s.Kind == SourceKind.Microphone && s.Target.IsAssigned && !s.NeedsReselect);

        string guidance;
        if (isDemoMode)
        {
            const string demoPrefix = "合成音の見本です。実際の再生・送信はありません。";
            guidance = snap.IsStopping
                ? $"{demoPrefix}停止しています。"
                : snap.IsStoppingSend
                    ? $"{demoPrefix}送信を停止しています。"
                    : snap.IsStarting
                        ? (snap.Mode == AppMode.Preview
                            ? $"{demoPrefix}入力メーターを開始しています。"
                            : $"{demoPrefix}開始しています。")
                        : snap.Mode switch
                        {
                            AppMode.Error => $"{demoPrefix}エラーが発生しました。下の内容を確認し、［停止中に戻る］を押してください。",
                            AppMode.Preview => $"{demoPrefix}音量だけを表示しています。モニター出力にも相手にも送りません。",
                            AppMode.Checking => $"{demoPrefix}確認中の表示を試しています（相手へは送っていません）。",
                            AppMode.Sending => $"{demoPrefix}仮想マイクごとの状態を列で確認してください。送信を止めても確認中の表示は続きます。",
                            _ => snap.HasUnconfirmedInputs
                                ? $"{demoPrefix}{UnconfirmedInputsGuidance}。"
                                : hasCapturableSource
                                    ? $"{demoPrefix}［入力メーターを開始］で音量表示を、［モニター出力で確認］や［送信を開始］で各状態の表示を試せます。"
                                    : $"{demoPrefix}［入力メーターを開始］、［モニター出力で確認］、［送信を開始］の表示を試せます。［＋音源］で音源を追加するか、行で選び直してください。"
                        };

            if (snap.HasUnconfirmedInputs && !guidance.Contains(UnconfirmedInputsGuidance, StringComparison.Ordinal))
                guidance += $" {UnconfirmedInputsGuidance}。";
        }
        else
        {
            guidance = snap.IsStopping
                ? "停止しています。完了するまでお待ちください。"
                : snap.IsStoppingSend
                    ? "送信を停止しています。仮想マイクを外し終えるまでお待ちください。"
                    : snap.IsStarting
                        ? (snap.Mode == AppMode.Preview
                            ? "入力メーターを開始しています。完了するまでお待ちください。"
                            : "開始しています。完了するまでお待ちください。")
                        : snap.Mode switch
                        {
                            AppMode.Error => "エラーが発生しました。下の内容を確認し、［停止中に戻る］を押してください。",
                            AppMode.Preview => "音量だけを表示しています。モニター出力にも相手にも送りません。",
                            AppMode.Checking => "入力の音量と『モニター出力』に流す音を確認できます。相手へは送っていません。",
                            AppMode.Sending => "仮想マイクごとの状態を列で確認してください。送信を止めても入力とモニター出力は続きます。",
                            _ => snap.HasUnconfirmedInputs
                                ? $"{UnconfirmedInputsGuidance}。"
                                : hasCapturableSource
                                    ? (hasCapturableMic
                                        ? "音は取り込んでいません。音量だけ見るには［入力メーターを開始］、相手に送らずに聴くには［モニター出力で確認］を押してください。マイクを使用します。Windowsに使用中と表示されることがあります。"
                                        : "音は取り込んでいません。音量だけ見るには［入力メーターを開始］、相手に送らずに聴くには［モニター出力で確認］を押してください。")
                                    : "音は取り込んでいません。音量だけ見るには［入力メーターを開始］、相手に送らずに聴くには［モニター出力で確認］を押してください。［＋音源］で音源を追加するか、行で選び直してください。"
                        };

            if (snap.HasUnconfirmedInputs && !guidance.Contains(UnconfirmedInputsGuidance, StringComparison.Ordinal))
                guidance += $" {UnconfirmedInputsGuidance}。";
        }

        if (snap.Mode == AppMode.Error && snap.HasUnconfirmedInputs && !string.IsNullOrEmpty(snap.ErrorMessage))
        {
            if (snap.NeedsAudioCheckWarning && !guidance.Contains("相手へ音が届いていないか", StringComparison.Ordinal))
                guidance += " 相手へ音が届いていないか確かめてください。";
            if (snap.ErrorMessage.Contains("録音の終了と保存結果", StringComparison.Ordinal) &&
                !guidance.Contains("録音の終了と保存結果", StringComparison.Ordinal))
            {
                guidance += " 録音の終了と保存結果を確認できません。";
            }
        }

        if (controller.IsPowerNotificationRegistrationFailed && snap.Mode != AppMode.Error)
            guidance += " 電源通知の登録に失敗しています。下の［再登録］を押してください。";

        return guidance;
    }

    private void UpdateHeader(AppSnapshot snap, AppSnapshot? prev)
    {
        bool headerLayoutAffected = prev is null ||
            prev.Mode != snap.Mode ||
            prev.StatusText != snap.StatusText ||
            prev.IsStarting != snap.IsStarting ||
            prev.IsStopping != snap.IsStopping ||
            prev.IsStoppingSend != snap.IsStoppingSend ||
            prev.IsRecording != snap.IsRecording ||
            prev.IsStoppingRecording != snap.IsStoppingRecording;

        if (headerLayoutAffected)
        {
            string displayStatus = FormatDisplayStatusText(snap.StatusText);
            StatusTextBlock.Text = displayStatus;
            AutomationProperties.SetName(StatusTextBlock, displayStatus);
            (Geometry icon, string brushKey) = snap.Mode switch
            {
                AppMode.Sending when !snap.IsStopping && !snap.IsStoppingSend => (Icons.StatusSending, "OnBrush"),
                AppMode.Checking when !snap.IsStopping => (Icons.StatusChecking, "EarBrush"),
                AppMode.Preview when !snap.IsStopping => (Icons.StatusPreview, "PreviewBrush"),
                AppMode.Error => (Icons.StatusError, "MuteBrush"),
                _ => (Icons.StatusStopped, "SubBrush")
            };
            StatusIconHost.Content = Icons.CreateResourceBound(icon, brushKey, "IconSizeStatus");
            StatusTextBlock.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        }

        if (prev is null || prev.PresetName != snap.PresetName)
            UpdatePresetPickerVisual(snap.PresetName);

        bool overlayBlocking = snap.Overlay.IsOpen || isSaveAsOverlayOpen;

        PresetPickerButton.IsEnabled = snap.CanUsePresetControls && !isSaveAsOverlayOpen;
        PresetSaveMenuButton.IsEnabled = snap.CanUsePresetControls && !isSaveAsOverlayOpen;
        SettingsButton.IsEnabled = snap.CanOpenSettings && !isSaveAsOverlayOpen;

        bool isPreviewStopButton = snap.Mode == AppMode.Preview;
        PreviewMeterButton.Visibility = snap.Mode is AppMode.Stopped or AppMode.Preview ? Visibility.Visible : Visibility.Collapsed;
        PreviewMeterButton.IsEnabled = isPreviewStopButton
            ? !snap.IsStopping && !overlayBlocking
            : snap.CanStartPreview && !overlayBlocking;
        if (lastPreviewButtonIsStop != isPreviewStopButton)
        {
            lastPreviewButtonIsStop = isPreviewStopButton;
            string previewLabel = isPreviewStopButton ? "入力メーターを停止" : "入力メーターを開始";
            SetIconButtonContent(
                PreviewMeterButton,
                isPreviewStopButton ? Icons.StopSquare : Icons.StatusPreview,
                previewLabel,
                filled: isPreviewStopButton);
            AutomationProperties.SetName(PreviewMeterButton, previewLabel);
        }
        string previewDescription = BuildPreviewButtonDescription(snap);
        PreviewMeterButton.ToolTip = previewDescription;
        AutomationProperties.SetHelpText(PreviewMeterButton, previewDescription);

        StartCheckButton.Visibility = snap.Mode is AppMode.Stopped or AppMode.Preview ? Visibility.Visible : Visibility.Collapsed;
        StartCheckButton.IsEnabled = snap.CanStartCheck && !overlayBlocking;
        string checkDescription = BuildStartCheckDescription(snap);
        StartCheckButton.ToolTip = checkDescription;
        AutomationProperties.SetHelpText(StartCheckButton, checkDescription);

        StartSendButton.Visibility = snap.Mode is AppMode.Stopped or AppMode.Preview or AppMode.Checking ? Visibility.Visible : Visibility.Collapsed;
        StartSendButton.IsEnabled = snap.CanStartSend && !overlayBlocking;
        string sendDescription = BuildStartSendDescription();
        StartSendButton.ToolTip = sendDescription;
        AutomationProperties.SetHelpText(StartSendButton, sendDescription);

        StopSendButton.Visibility = snap.Mode == AppMode.Sending ? Visibility.Visible : Visibility.Collapsed;
        StopSendButton.IsEnabled = snap.CanStopSend;
        string stopSendDescription = BuildStopSendDescription();
        StopSendButton.ToolTip = stopSendDescription;
        AutomationProperties.SetHelpText(StopSendButton, stopSendDescription);

        UpdateRecordingHeader(snap, overlayBlocking);
        StopAllButton.IsEnabled = snap.CanStopAll;

        if (headerLayoutAffected)
            UpdateResponsiveHeaderPlacement(ActualWidth > 0 ? ActualWidth : Width);
    }

    private void UpdateBanners(AppSnapshot snap, AppSnapshot? prev)
    {
        string guidance = BuildStatusGuidanceText(snap);
        StatusGuidanceText.Text = guidance;
        AutomationProperties.SetName(StatusGuidanceText, guidance);
        if (prev is not null && !prev.HasUnconfirmedInputs && snap.HasUnconfirmedInputs)
            StatusGuidanceBanner.BringIntoView();

        bool showDemo = isDemoMode;
        bool showPlaceholder = snap.UsingPlaceholderOutputs && !string.IsNullOrEmpty(snap.PlaceholderNotice);
        InfoStripBanner.Visibility = (showDemo || showPlaceholder) ? Visibility.Visible : Visibility.Collapsed;

        DemoBadgeText.Visibility = showDemo ? Visibility.Visible : Visibility.Collapsed;
        if (showDemo)
            DemoBadgeText.Text = DemoRuntime.DemoBannerText;

        PlaceholderBannerText.Visibility = showPlaceholder ? Visibility.Visible : Visibility.Collapsed;
        if (showPlaceholder)
            PlaceholderBannerText.Text = snap.PlaceholderNotice!;

        bool wasHeadphoneVisible = HeadphoneBanner.Visibility == Visibility.Visible;
        HeadphoneBanner.Visibility = snap.HeadphoneWarningPending ? Visibility.Visible : Visibility.Collapsed;
        if (!wasHeadphoneVisible && HeadphoneBanner.Visibility == Visibility.Visible)
            HeadphoneBanner.BringIntoView();

        bool hearingAppInEar = IsHearingAppAudioInEar(snap);
        if (!hearingAppInEar)
            earOverlapDismissedForCurrentSession = false;

        bool wasEarOverlapVisible = EarOverlapBanner.Visibility == Visibility.Visible;
        bool showEarOverlap = hearingAppInEar && !earOverlapDismissedForCurrentSession;
        EarOverlapBanner.Visibility = showEarOverlap ? Visibility.Visible : Visibility.Collapsed;
        if (showEarOverlap)
        {
            AutomationProperties.SetName(EarOverlapBannerText, DestinationValidator.EarOverlapAdvisoryText);
            UpdateVolumeMixerLaunchErrorUi();
            if (!wasEarOverlapVisible)
                EarOverlapBanner.BringIntoView();
        }
        else if (!snap.Overlay.IsOpen)
        {
            volumeMixerLaunchErrorNotice = null;
            UpdateVolumeMixerLaunchErrorUi();
        }

        bool wasErrorVisible = ErrorBanner.Visibility == Visibility.Visible;
        if (snap.Mode == AppMode.Error)
        {
            ErrorBanner.Visibility = Visibility.Visible;
            ErrorTitleText.Text = snap.NeedsAudioCheckWarning
                ? "出力の停止に失敗しました"
                : "エラーが発生しました";
            ErrorMessageText.Text = snap.ErrorMessage ?? "エラーが発生しました。停止中に戻してからやり直してください。";
            ErrorReturnToStoppedButton.IsEnabled = snap.CanReturnToStopped;
            ErrorStoppingHintText.Visibility = snap.CanReturnToStopped ? Visibility.Collapsed : Visibility.Visible;

            if (snap.ErrorCode is int code && code != 0)
            {
                ErrorCodeText.Text = $"エラー番号：0x{unchecked((uint)code):X8}";
                ErrorDetailExpander.Visibility = Visibility.Visible;
            }
            else
            {
                ErrorDetailExpander.Visibility = Visibility.Collapsed;
            }

            if (!wasErrorVisible)
                ErrorBanner.BringIntoView();
        }
        else
        {
            ErrorBanner.Visibility = Visibility.Collapsed;
        }

        UpdateBannerScrollMaxHeight();

        AddSourceButton.IsEnabled = snap.CanAddSource && !isSaveAsOverlayOpen;
        AddSourceButton.ToolTip = snap.CanAddSource ? "音源を追加" : snap.AddSourceDisabledReason ?? "音源を追加できません";
        AddDestinationButton.IsEnabled = snap.CanAddDestination && !isSaveAsOverlayOpen;
        AddDestinationButton.ToolTip = snap.CanAddDestination ? "仮想マイクを追加" : snap.AddDestinationDisabledReason ?? "仮想マイクを追加できません";
    }

    private void UpdateTableStructureIfNeeded(AppSnapshot snap)
    {
        bool sameSources = currentSourceIds.Length == snap.Sources.Count;
        if (sameSources)
        {
            for (int i = 0; i < currentSourceIds.Length; i++)
            {
                if (currentSourceIds[i] != snap.Sources[i].Id)
                {
                    sameSources = false;
                    break;
                }
            }
        }

        bool sameDests = currentDestIds.Length == snap.Destinations.Count;
        if (sameDests)
        {
            for (int i = 0; i < currentDestIds.Length; i++)
            {
                if (currentDestIds[i] != snap.Destinations[i].Id)
                {
                    sameDests = false;
                    break;
                }
            }
        }

        if (sameSources && sameDests)
            return;

        currentSourceIds = snap.Sources.Select(s => s.Id).ToArray();
        currentDestIds = snap.Destinations.Select(d => d.Id).ToArray();

        var validSrcSet = currentSourceIds.ToHashSet();
        var validDstSet = currentDestIds.ToHashSet();

        foreach (int id in sourceHeaders.Keys.Where(k => !validSrcSet.Contains(k)).ToList())
            sourceHeaders.Remove(id);
        foreach (int id in destHeaders.Keys.Where(k => !validDstSet.Contains(k)).ToList())
            destHeaders.Remove(id);
        foreach ((int sid, int did) key in cellControls.Keys.Where(k => !validSrcSet.Contains(k.SourceId) || !validDstSet.Contains(k.DestId)).ToList())
            cellControls.Remove(key);

        double baseRowH = TryFindResource("RowMinHeight") is double rh ? rh : 94.0;
        double baseColW = TryFindResource("DestColumnWidth") is double cw ? cw : 244.0;

        SourceHeaderGrid.Children.Clear();
        SourceHeaderGrid.RowDefinitions.Clear();
        for (int r = 0; r < snap.Sources.Count; r++)
        {
            SourceSnapshot s = snap.Sources[r];
            SourceHeaderGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(baseRowH) });

            if (!sourceHeaders.TryGetValue(s.Id, out SourceHeaderControl? sh))
            {
                sh = new SourceHeaderControl(s.Id);
                sh.HeaderFocused += id =>
                {
                    lastTableFocus = new FocusTarget(FocusArea.SourceHeader, id);
                    controller.SetFocus(lastTableFocus);
                };
                sh.MuteToggled += id => { controller.ToggleRowMute(id); ApplySnapshot(controller.GetSnapshot()); };
                sh.ReselectRequested += id => { controller.OpenReselectSourceOverlay(id); ApplySnapshot(controller.GetSnapshot()); };
                sh.RemoveRequested += id => { controller.RemoveSource(id); ApplySnapshot(controller.GetSnapshot()); };
                sh.RenameCommitted += (id, name) => { controller.RenameSource(id, name); ApplySnapshot(controller.GetSnapshot()); };
                sh.StopAllRequested += () => { controller.StopAll(); ApplySnapshot(controller.GetSnapshot()); };
                sourceHeaders[s.Id] = sh;
            }

            Grid.SetRow(sh, r);
            SourceHeaderGrid.Children.Add(sh);
        }

        DestHeaderGrid.Children.Clear();
        DestHeaderGrid.ColumnDefinitions.Clear();
        for (int c = 0; c < snap.Destinations.Count; c++)
        {
            DestinationSnapshot d = snap.Destinations[c];
            DestHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(baseColW) });

            if (!destHeaders.TryGetValue(d.Id, out DestinationHeaderControl? dh))
            {
                dh = new DestinationHeaderControl(d.Id, d.Kind);
                dh.HeaderFocused += id =>
                {
                    lastTableFocus = new FocusTarget(FocusArea.DestinationHeader, id);
                    controller.SetFocus(lastTableFocus);
                };
                dh.MuteToggled += id => { controller.ToggleColumnMute(id); ApplySnapshot(controller.GetSnapshot()); };
                dh.ListenToggled += id => { controller.ToggleListenDestination(id); ApplySnapshot(controller.GetSnapshot()); };
                dh.ReselectRequested += id => { controller.OpenReselectDestinationOverlay(id); ApplySnapshot(controller.GetSnapshot()); };
                dh.RewaitRequested += id => { controller.RewaitDestination(id); ApplySnapshot(controller.GetSnapshot()); };
                dh.ClearMonitorRequested += id => { controller.ClearMonitorDevice(id); ApplySnapshot(controller.GetSnapshot()); };
                dh.RemoveRequested += id => { controller.RemoveDestination(id); ApplySnapshot(controller.GetSnapshot()); };
                dh.RenameCommitted += (id, name) => { controller.RenameDestination(id, name); ApplySnapshot(controller.GetSnapshot()); };
                dh.TargetAppSelected += (id, appId) => { controller.SetDestinationTargetApp(id, appId); ApplySnapshot(controller.GetSnapshot()); };
                dh.StopAllRequested += () => { controller.StopAll(); ApplySnapshot(controller.GetSnapshot()); };
                destHeaders[d.Id] = dh;
            }

            Grid.SetRow(dh, 0);
            Grid.SetColumn(dh, c);
            DestHeaderGrid.Children.Add(dh);
        }

        CellGrid.Children.Clear();
        CellGrid.RowDefinitions.Clear();
        CellGrid.ColumnDefinitions.Clear();
        for (int r = 0; r < snap.Sources.Count; r++)
            CellGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(baseRowH) });
        for (int c = 0; c < snap.Destinations.Count; c++)
            CellGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(baseColW) });

        for (int r = 0; r < snap.Sources.Count; r++)
        {
            int sid = snap.Sources[r].Id;
            for (int c = 0; c < snap.Destinations.Count; c++)
            {
                int did = snap.Destinations[c].Id;
                if (!cellControls.TryGetValue((sid, did), out TableCellControl? cell))
                {
                    cell = new TableCellControl(sid, did);
                    cell.CellFocused += (sId, dId) =>
                    {
                        lastTableFocus = new FocusTarget(FocusArea.Cell, sId, dId);
                        controller.SetFocus(lastTableFocus);
                    };
                    cell.LockToggled += (sId, dId) => { controller.ToggleCellLock(sId, dId); ApplySnapshot(controller.GetSnapshot()); };
                    cell.VolumeChanged += (sId, dId, pct) => { controller.SetCellVolume(sId, dId, pct); ApplySnapshot(controller.GetSnapshot()); };
                    cell.MuteToggled += (sId, dId) => { controller.ToggleCellMute(sId, dId); ApplySnapshot(controller.GetSnapshot()); };
                    cell.ListenToggled += (sId, dId) => { controller.ToggleListenCell(sId, dId); ApplySnapshot(controller.GetSnapshot()); };
                    cellControls[(sid, did)] = cell;
                }

                Grid.SetRow(cell, r);
                Grid.SetColumn(cell, c);
                CellGrid.Children.Add(cell);
            }
        }

        EmptyTableHint.Visibility = (snap.Sources.Count == 0 && !snap.Destinations.Any(d => d.Kind == DestinationKind.VirtualMic))
            ? Visibility.Visible
            : Visibility.Collapsed;

        SyncRowAndHeaderHeights();
        UpdateColumnWidths();
    }

    /// <summary>
    /// Keeps SourceHeaderGrid and CellGrid at identical per-row heights,
    /// and CornerCell and DestHeaderGrid at identical header height.
    /// </summary>
    internal void SyncRowAndHeaderHeights()
    {
        double baseHeaderH = TryFindResource("DestHeaderMinHeight") is double hh ? hh : 102.0;
        double baseRowH = TryFindResource("RowMinHeight") is double rh ? rh : 94.0;
        double srcW = SourceHeaderColDef.Width.Value;
        double colW = DestHeaderGrid.ColumnDefinitions.Count > 0
            ? DestHeaderGrid.ColumnDefinitions[0].Width.Value
            : (TryFindResource("DestColumnWidth") is double cw ? cw : 244.0);

        // Measure header row: max of CornerCell and all DestinationHeaders
        CornerCell.Measure(new Size(srcW, double.PositiveInfinity));
        double headerH = Math.Max(baseHeaderH, Math.Ceiling(CornerCell.DesiredSize.Height));
        foreach (DestinationHeaderControl dh in destHeaders.Values)
        {
            dh.Measure(new Size(colW, double.PositiveInfinity));
            headerH = Math.Max(headerH, Math.Ceiling(dh.DesiredSize.Height));
        }
        HeaderRowDef.Height = new GridLength(headerH);
        DestHeaderInnerRowDef.Height = new GridLength(headerH);

        // Measure each row r: max of SourceHeader and all Cells in row r
        int rowCount = Math.Min(SourceHeaderGrid.RowDefinitions.Count, CellGrid.RowDefinitions.Count);
        for (int r = 0; r < rowCount && r < currentSourceIds.Length; r++)
        {
            int sid = currentSourceIds[r];
            double rowH = baseRowH;

            if (sourceHeaders.TryGetValue(sid, out SourceHeaderControl? sh))
            {
                sh.Measure(new Size(srcW, double.PositiveInfinity));
                rowH = Math.Max(rowH, Math.Ceiling(sh.DesiredSize.Height));
            }

            foreach (int did in currentDestIds)
            {
                if (cellControls.TryGetValue((sid, did), out TableCellControl? cell))
                {
                    cell.Measure(new Size(colW, double.PositiveInfinity));
                    rowH = Math.Max(rowH, Math.Ceiling(cell.DesiredSize.Height));
                }
            }

            var unified = new GridLength(rowH);
            SourceHeaderGrid.RowDefinitions[r].Height = unified;
            CellGrid.RowDefinitions[r].Height = unified;
        }
    }

    private void UpdateColumnWidths() => UpdateColumnWidthsForWidth(0);

    internal void UpdateColumnWidthsForWidth(double overrideTotalWidth)
    {
        if (overrideTotalWidth > 0)
            UpdateResponsiveHeaderPlacement(overrideTotalWidth);

        int colCount = DestHeaderGrid.ColumnDefinitions.Count;
        if (colCount == 0)
            return;

        double minColWidth = TryFindResource("DestColumnWidth") is double w ? w : 244.0;
        double available = BodyScrollViewer.ViewportWidth > 0
            ? BodyScrollViewer.ViewportWidth
            : overrideTotalWidth > 0
                ? Math.Max(0, overrideTotalWidth - 56 - SourceHeaderColDef.Width.Value)
                : Math.Max(0, ActualWidth - 56 - SourceHeaderColDef.Width.Value);

        double colWidth = available > 0
            ? Math.Max(minColWidth, Math.Floor(available / colCount))
            : minColWidth;

        for (int c = 0; c < colCount; c++)
        {
            DestHeaderGrid.ColumnDefinitions[c].Width = new GridLength(colWidth);
            if (c < CellGrid.ColumnDefinitions.Count)
                CellGrid.ColumnDefinitions[c].Width = new GridLength(colWidth);
        }

        UpdateHeaderScrollbarGutters();
        SyncRowAndHeaderHeights();
        UpdateTableCornerClip();
    }

    private void UpdateHeaderScrollbarGutters()
    {
        // Reserve exact scrollbar thickness on headers so ScrollableWidth/ScrollableHeight match BodyScrollViewer.
        double vBar = BodyScrollViewer.ComputedVerticalScrollBarVisibility == Visibility.Visible
            ? Math.Max(0, BodyScrollViewer.ActualWidth - BodyScrollViewer.ViewportWidth)
            : 0;
        double hBar = BodyScrollViewer.ComputedHorizontalScrollBarVisibility == Visibility.Visible
            ? Math.Max(0, BodyScrollViewer.ActualHeight - BodyScrollViewer.ViewportHeight)
            : 0;

        if (vBar == 0 && BodyScrollViewer.ComputedVerticalScrollBarVisibility == Visibility.Visible)
            vBar = SystemParameters.VerticalScrollBarWidth;
        if (hBar == 0 && BodyScrollViewer.ComputedHorizontalScrollBarVisibility == Visibility.Visible)
            hBar = SystemParameters.HorizontalScrollBarHeight;

        if (Math.Abs(DestHeaderGrid.Margin.Right - vBar) > 0.1)
            DestHeaderGrid.Margin = new Thickness(0, 0, vBar, 0);
        if (Math.Abs(SourceHeaderGrid.Margin.Bottom - hBar) > 0.1)
            SourceHeaderGrid.Margin = new Thickness(0, 0, 0, hBar);
    }

    private void UpdateTableContents(AppSnapshot snap)
    {
        bool overlayOpen = snap.Overlay.IsOpen || isSaveAsOverlayOpen;

        for (int r = 0; r < snap.Sources.Count; r++)
        {
            SourceSnapshot s = snap.Sources[r];
            if (sourceHeaders.TryGetValue(s.Id, out SourceHeaderControl? sh))
            {
                bool isFocused = !overlayOpen &&
                    snap.Focus.Area == FocusArea.SourceHeader &&
                    snap.Focus.PrimaryId == s.Id;
                sh.Update(s, isFocused);
            }
        }

        for (int c = 0; c < snap.Destinations.Count; c++)
        {
            DestinationSnapshot d = snap.Destinations[c];
            if (destHeaders.TryGetValue(d.Id, out DestinationHeaderControl? dh))
            {
                bool isListenDest = snap.Listening.Kind == ListeningKind.Destination &&
                    snap.Listening.DestinationId == d.Id;
                bool isFocused = !overlayOpen &&
                    snap.Focus.Area == FocusArea.DestinationHeader &&
                    snap.Focus.PrimaryId == d.Id;
                dh.Update(d, isListenDest, isFocused, snap.Sources);
            }
        }

        var sourceById = snap.Sources.ToDictionary(s => s.Id);
        var destById = snap.Destinations.ToDictionary(d => d.Id);

        foreach (((int sid, int did), CellSnapshot cellSnap) in snap.Cells)
        {
            if (cellControls.TryGetValue((sid, did), out TableCellControl? ctrl) &&
                sourceById.TryGetValue(sid, out SourceSnapshot? s) &&
                destById.TryGetValue(did, out DestinationSnapshot? d))
            {
                bool isFocused = !overlayOpen &&
                    snap.Focus.Area == FocusArea.Cell &&
                    snap.Focus.PrimaryId == sid &&
                    snap.Focus.SecondaryId == did;
                ctrl.Update(cellSnap, s.Name, d.Name, s, d, isFocused);
            }
        }
    }

    private void UpdateFooter(AppSnapshot snap, AppSnapshot? prev)
    {
        if (snap.Listening.Kind != ListeningKind.None && !string.IsNullOrEmpty(snap.ListeningText))
        {
            FooterListeningText.Text = snap.ListeningText;
            FooterListeningPanel.Visibility = Visibility.Visible;
        }
        else
        {
            FooterListeningPanel.Visibility = Visibility.Collapsed;
        }

        string? footerNotice = snap.Notice;
        if (string.IsNullOrEmpty(footerNotice))
            footerNotice = themeSaveErrorNotice;
        if (string.IsNullOrEmpty(footerNotice))
        {
            SourceSnapshot? lostSrc = snap.Sources.FirstOrDefault(s => s.RuntimeState is CaptureState.Lost or CaptureState.Failed);
            DestinationSnapshot? lostDst = snap.Destinations.FirstOrDefault(d => d.RuntimeState is CaptureState.Lost or CaptureState.Failed);
            if (lostSrc is not null)
                footerNotice = $"{lostSrc.Name}は{lostSrc.StatusText ?? "利用できません"}";
            else if (lostDst is not null)
                footerNotice = $"{lostDst.Name}は{lostDst.StatusText ?? "利用できません"}";
        }

        if (!string.IsNullOrEmpty(footerNotice))
        {
            FooterNoticeText.Text = footerNotice;
            FooterNoticePanel.Visibility = Visibility.Visible;
        }
        else
        {
            FooterNoticePanel.Visibility = Visibility.Collapsed;
        }

        bool showRetryPower = controller.IsPowerNotificationRegistrationFailed;
        RetryPowerRegisterButton.Visibility = showRetryPower ? Visibility.Visible : Visibility.Collapsed;
        RetryPowerRegisterButton.IsEnabled = showRetryPower && !snap.Overlay.IsOpen && !isSaveAsOverlayOpen;

        UndoButton.IsEnabled = snap.CanUndo && !snap.Overlay.IsOpen && !isSaveAsOverlayOpen;
        UndoButton.ToolTip = snap.CanUndo && !string.IsNullOrEmpty(snap.UndoText)
            ? $"{snap.UndoText}（Ctrl+Z で元に戻す）"
            : "元に戻す操作はありません";
    }

    private bool UpdateOverlay(AppSnapshot snap, AppSnapshot? prev)
    {
        if (isSaveAsOverlayOpen)
        {
            OverlayVeil.Visibility = Visibility.Visible;
            return false;
        }

        OverlaySnapshot ov = snap.Overlay;
        if (!ov.IsOpen)
        {
            if (OverlayVeil.Visibility == Visibility.Visible)
            {
                OverlayVeil.Visibility = Visibility.Collapsed;
                OverlayBodyPanel.Children.Clear();
                overlayCandidateButtons.Clear();
                overlayAutoReduceButton = null;
                overlayThemeButtons.Clear();
                overlayThemeErrorBanner = null;
                overlayThemeErrorText = null;
                overlayHighContrastNote = null;
                overlayEarOverlapAdvisory = null;
                overlayEarOverlapAdvisoryText = null;
                overlayOpenVolumeMixerButton = null;
                overlayEarOverlapErrorText = null;
                overlayPreviewNoticeBanner = null;
                overlayPreviewNoticeText = null;
                ForgetRecordingSettingsControls();
                lastRenderedOverlay = null;
                volumeMixerLaunchErrorNotice = null;
                UpdateVolumeMixerLaunchErrorUi();
            }
            return false;
        }

        bool wasOverlayVisible = OverlayVeil.Visibility == Visibility.Visible;
        bool overlayKindChanged = lastRenderedOverlay is not null && lastRenderedOverlay.Kind != ov.Kind;
        OverlayVeil.Visibility = Visibility.Visible;
        if (!wasOverlayVisible || overlayKindChanged)
        {
            volumeMixerLaunchErrorNotice = null;
            UpdateVolumeMixerLaunchErrorUi();
        }

        bool overlayChanged = lastRenderedOverlay is null ||
            lastRenderedOverlay.Kind != ov.Kind ||
            lastRenderedOverlay.IsLoading != ov.IsLoading ||
            lastRenderedOverlay.LoadFailures != ov.LoadFailures ||
            lastRenderedOverlay.LimitMessage != ov.LimitMessage ||
            lastRenderedOverlay.AppsSupported != ov.AppsSupported ||
            !lastRenderedOverlay.Candidates.SequenceEqual(ov.Candidates) ||
            (ov.Kind == OverlayKind.Settings && prev?.AutoReduce != snap.AutoReduce) ||
            (ov.Kind is OverlayKind.AddSource or OverlayKind.ReselectSource && (prev?.Mode == AppMode.Preview) != (snap.Mode == AppMode.Preview));

        if (!overlayChanged)
            return false;

        lastRenderedOverlay = ov;
        overlayCandidateButtons.Clear();
        overlayAutoReduceButton = null;
        overlayThemeButtons.Clear();
        overlayThemeErrorBanner = null;
        overlayThemeErrorText = null;
        overlayHighContrastNote = null;
        overlayEarOverlapAdvisory = null;
        overlayEarOverlapAdvisoryText = null;
        overlayOpenVolumeMixerButton = null;
        overlayEarOverlapErrorText = null;
        overlayPreviewNoticeBanner = null;
        overlayPreviewNoticeText = null;
        ForgetRecordingSettingsControls();
        OverlayBodyPanel.Children.Clear();

        DestinationSnapshot? reselectTarget = ov.Kind == OverlayKind.ReselectDestination && ov.TargetId is int tid
            ? snap.Destinations.FirstOrDefault(d => d.Id == tid)
            : null;

        OverlayTitleText.Text = ov.Kind switch
        {
            OverlayKind.AddSource => "音源を追加",
            OverlayKind.ReselectSource => "音源を選び直す",
            OverlayKind.AddDestination => "仮想マイクを追加",
            OverlayKind.ReselectDestination when reselectTarget is not null &&
                DestinationHeaderControl.IsUnselectedMonitor(reselectTarget) => "機器を選ぶ",
            OverlayKind.ReselectDestination => "送り先を選び直す",
            OverlayKind.Settings => "設定",
            _ => string.Empty
        };

        OverlayRefreshButton.Visibility = ov.Kind == OverlayKind.Settings ? Visibility.Collapsed : Visibility.Visible;
        OverlayFooterHintText.Text = ov.Kind switch
        {
            OverlayKind.AddSource or OverlayKind.ReselectSource =>
                "出てこないときは、アプリで音を鳴らしてから［更新］を押してください。",
            OverlayKind.AddDestination or OverlayKind.ReselectDestination =>
                "機器をつなぎ直したときは［更新］を押してください。",
            _ => string.Empty
        };

        if (ov.Kind == OverlayKind.Settings)
        {
            BuildSettingsOverlayBody(snap);
            OverlayCloseButton.SetResourceReference(StyleProperty, "PrimaryButtonStyle");
        }
        else
        {
            OverlayCloseButton.SetResourceReference(StyleProperty, "HeaderButtonStyle");
            BuildCandidateOverlayBody(ov, snap, reselectTarget);
        }

        return true;
    }

    private void BuildSettingsOverlayBody(AppSnapshot snap)
    {
        var row = new Grid { Margin = new Thickness(20, 12, 20, 12) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var textPanel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
        var title = new TextBlock
        {
            Text = "重なった音を自動で下げる",
            FontWeight = FontWeights.SemiBold
        };
        title.SetResourceReference(TextBlock.FontSizeProperty, "FontBody");
        title.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");
        textPanel.Children.Add(title);

        var desc = new TextBlock
        {
            Text = "音が重なって大きくなりすぎたとき、音割れを防ぎます。切った場合は音割れ時に2秒間「音割れ」と表示します。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0)
        };
        desc.SetResourceReference(TextBlock.FontSizeProperty, "FontSmall");
        desc.SetResourceReference(TextBlock.ForegroundProperty, "SubBrush");
        textPanel.Children.Add(desc);

        Grid.SetColumn(textPanel, 0);
        row.Children.Add(textPanel);

        var switchContent = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        var stateLabel = new TextBlock
        {
            Text = snap.AutoReduce ? "入" : "切",
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        };
        stateLabel.SetResourceReference(TextBlock.FontSizeProperty, "FontBody");
        stateLabel.SetResourceReference(TextBlock.ForegroundProperty, snap.AutoReduce ? "OnBrush" : "SubBrush");
        switchContent.Children.Add(stateLabel);

        var thumb = new Border
        {
            Width = 20,
            Height = 20,
            CornerRadius = new CornerRadius(10),
            HorizontalAlignment = snap.AutoReduce ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(3, 0, 3, 0)
        };
        thumb.SetResourceReference(Border.BackgroundProperty, "PaperBrush");

        var track = new Border
        {
            Width = 46,
            Height = 26,
            CornerRadius = new CornerRadius(13),
            BorderThickness = new Thickness(1),
            Child = thumb
        };
        track.SetResourceReference(Border.BackgroundProperty, snap.AutoReduce ? "OnBrush" : "RailBrush");
        track.SetResourceReference(Border.BorderBrushProperty, snap.AutoReduce ? "OnBrush" : "EdgeBrush");
        switchContent.Children.Add(track);

        var switchBtn = new Button
        {
            Padding = new Thickness(8, 4, 8, 4),
            Cursor = Cursors.Hand,
            BorderThickness = new Thickness(1),
            Content = switchContent
        };
        switchBtn.SetResourceReference(StyleProperty, "MixButtonStyle");
        switchBtn.SetResourceReference(Control.BackgroundProperty, "PaperBrush");
        switchBtn.SetResourceReference(Control.BorderBrushProperty, "EdgeBrush");
        AutomationProperties.SetName(switchBtn, snap.AutoReduce ? "重なった音を自動で下げる：入" : "重なった音を自動で下げる：切");
        switchBtn.GotKeyboardFocus += (_, _) => controller.SetFocus(new FocusTarget(FocusArea.OverlayAutoReduceToggle));
        switchBtn.Click += (_, _) =>
        {
            controller.SetAutoReduce(!controller.GetSnapshot().AutoReduce);
            ApplySnapshot(controller.GetSnapshot());
        };
        overlayAutoReduceButton = switchBtn;

        Grid.SetColumn(switchBtn, 1);
        row.Children.Add(switchBtn);
        OverlayBodyPanel.Children.Add(row);

        // Divider between AutoReduce and Display Mode
        var divider = new Border
        {
            Height = 1,
            Margin = new Thickness(20, 4, 20, 4)
        };
        divider.SetResourceReference(Border.BackgroundProperty, "EdgeBrush");
        OverlayBodyPanel.Children.Add(divider);

        // Display Mode (System / Light / Dark)
        var themeSection = new StackPanel { Margin = new Thickness(20, 12, 20, 12) };

        var themeTitle = new TextBlock
        {
            Text = "表示モード",
            FontWeight = FontWeights.SemiBold
        };
        themeTitle.SetResourceReference(TextBlock.FontSizeProperty, "FontBody");
        themeTitle.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");
        themeSection.Children.Add(themeTitle);

        var themeDesc = new TextBlock
        {
            Text = "画面の明るさを選びます。「システム」はWindowsの設定に合わせます。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 10)
        };
        themeDesc.SetResourceReference(TextBlock.FontSizeProperty, "FontSmall");
        themeDesc.SetResourceReference(TextBlock.ForegroundProperty, "SubBrush");
        themeSection.Children.Add(themeDesc);

        var radioGroupPanel = new WrapPanel
        {
            Orientation = Orientation.Horizontal
        };
        AutomationProperties.SetName(radioGroupPanel, "表示モード");

        (ThemePreference Pref, string Label)[] options =
        [
            (ThemePreference.System, "システム"),
            (ThemePreference.Light, "ライト"),
            (ThemePreference.Dark, "ダーク")
        ];

        updatingThemeRadioControls = true;
        try
        {
            for (int i = 0; i < options.Length; i++)
            {
                ThemePreference pref = options[i].Pref;
                string label = options[i].Label;
                var rb = new RadioButton
                {
                    Content = label,
                    GroupName = "ThemeModeGroup",
                    IsChecked = currentThemePreference == pref,
                    Margin = i < options.Length - 1 ? new Thickness(0, 0, 8, 4) : new Thickness(0, 0, 0, 4)
                };
                rb.SetResourceReference(StyleProperty, "ThemeOptionRadioStyle");
                AutomationProperties.SetName(rb, $"表示モード：{label}");
                AutomationProperties.SetPositionInSet(rb, i + 1);
                AutomationProperties.SetSizeOfSet(rb, options.Length);

                rb.GotKeyboardFocus += (_, _) => controller.SetFocus(new FocusTarget(FocusArea.OverlayThemeGroup));
                rb.Click += (_, _) =>
                {
                    if (!updatingThemeRadioControls)
                        SelectThemePreference(pref, focusOption: true);
                };

                overlayThemeButtons[pref] = rb;
                radioGroupPanel.Children.Add(rb);
            }
        }
        finally
        {
            updatingThemeRadioControls = false;
        }

        themeSection.Children.Add(radioGroupPanel);

        var hcNote = new TextBlock
        {
            Text = "Windowsのハイコントラストがオンのため、ハイコントラスト表示を優先しています。",
            TextWrapping = TextWrapping.Wrap,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 8, 0, 0),
            Visibility = Visibility.Collapsed
        };
        hcNote.SetResourceReference(TextBlock.FontSizeProperty, "FontSmall");
        hcNote.SetResourceReference(TextBlock.ForegroundProperty, "WarnBrush");
        overlayHighContrastNote = hcNote;
        themeSection.Children.Add(hcNote);

        var errText = new TextBlock
        {
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        errText.SetResourceReference(TextBlock.FontSizeProperty, "FontSmall");
        errText.SetResourceReference(TextBlock.ForegroundProperty, "MuteBrush");
        overlayThemeErrorText = errText;

        var errBanner = new Border
        {
            Margin = new Thickness(0, 10, 0, 0),
            Padding = new Thickness(12, 8, 12, 8),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Child = errText,
            Visibility = Visibility.Collapsed
        };
        errBanner.SetResourceReference(Border.BackgroundProperty, "PinkBrush");
        errBanner.SetResourceReference(Border.BorderBrushProperty, "MuteBrush");
        overlayThemeErrorBanner = errBanner;
        themeSection.Children.Add(errBanner);

        OverlayBodyPanel.Children.Add(themeSection);
        AddRecordingSettingsSection();
        UpdateSettingsThemeControlsInPlace();
    }

    private void UpdateSettingsThemeControlsInPlace()
    {
        bool isHC = systemThemeReader.IsHighContrast;
        string hcHelp = isHC
            ? "Windowsのハイコントラストがオンのため、ハイコントラスト表示を優先しています"
            : string.Empty;

        updatingThemeRadioControls = true;
        try
        {
            foreach ((ThemePreference pref, RadioButton rb) in overlayThemeButtons)
            {
                bool shouldCheck = currentThemePreference == pref;
                if (rb.IsChecked != shouldCheck)
                    rb.IsChecked = shouldCheck;
                AutomationProperties.SetHelpText(rb, hcHelp);
            }
        }
        finally
        {
            updatingThemeRadioControls = false;
        }

        if (overlayHighContrastNote is not null)
            overlayHighContrastNote.Visibility = isHC ? Visibility.Visible : Visibility.Collapsed;

        if (overlayThemeErrorBanner is not null && overlayThemeErrorText is not null)
        {
            bool hasErr = !string.IsNullOrEmpty(themeSaveErrorNotice);
            overlayThemeErrorText.Text = themeSaveErrorNotice ?? string.Empty;
            overlayThemeErrorBanner.Visibility = hasErr ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void BuildCandidateOverlayBody(OverlaySnapshot ov, AppSnapshot snap, DestinationSnapshot? reselectTarget)
    {
        if (!string.IsNullOrEmpty(ov.LoadErrorMessage))
            OverlayBodyPanel.Children.Add(CreateOverlayBanner(ov.LoadErrorMessage, isError: true));

        if (!string.IsNullOrEmpty(ov.LimitMessage))
            OverlayBodyPanel.Children.Add(CreateOverlayBanner(ov.LimitMessage, isError: false));

        if (ov.IsLoading)
        {
            var loading = new TextBlock
            {
                Text = "一覧を読み込んでいます...",
                Margin = new Thickness(20, 14, 20, 14)
            };
            loading.SetResourceReference(TextBlock.ForegroundProperty, "SubBrush");
            OverlayBodyPanel.Children.Add(loading);
            return;
        }

        string actionLabel = ov.Kind is OverlayKind.ReselectSource or OverlayKind.ReselectDestination
            ? "選ぶ"
            : "追加";

        if (ov.Kind is OverlayKind.AddSource or OverlayKind.ReselectSource)
        {
            if (snap.Mode == AppMode.Preview)
            {
                Border previewBanner = CreateOverlayInfoBanner(
                    "選ぶと入力メーターで音を取り込みます。",
                    out TextBlock previewText);
                overlayPreviewNoticeBanner = previewBanner;
                overlayPreviewNoticeText = previewText;
                OverlayBodyPanel.Children.Add(previewBanner);
            }

            AddOverlaySectionHeader("マイク");
            var mics = ov.Candidates.Where(c => c.IsMicrophone).ToList();
            if (mics.Count == 0)
            {
                AddOverlayEmptyText(ov.LoadFailures.HasFlag(CatalogLoadFailure.Microphones)
                    ? "マイクの一覧を取得できませんでした。"
                    : "使えるマイクが見つかりませんでした。");
            }
            else
            {
                foreach (OverlayCandidateSnapshot c in mics)
                    OverlayBodyPanel.Children.Add(CreateCandidateRow(c, Icons.Microphone, actionLabel));
            }

            AddOverlaySectionHeader("音を鳴らしているアプリ");
            if (!ov.AppsSupported)
            {
                AddOverlayEmptyText(ov.AppsUnsupportedMessage ?? "アプリの音を選ぶにはWindows 11が必要です");
            }
            else
            {
                var apps = ov.Candidates.Where(c => c.IsApp).ToList();
                if (apps.Count == 0)
                {
                    AddOverlayEmptyText(ov.LoadFailures.HasFlag(CatalogLoadFailure.Apps)
                        ? "アプリの一覧を取得できませんでした。"
                        : "いま音を鳴らしているアプリはありません。アプリで音を鳴らしてから［更新］を押してください。");
                }
                else
                {
                    foreach (OverlayCandidateSnapshot c in apps)
                        OverlayBodyPanel.Children.Add(CreateCandidateRow(c, Icons.AppWindow, actionLabel));
                }
            }
        }
        else
        {
            var vmics = ov.Candidates.Where(c => c.IsVirtualMic).ToList();
            var ears = ov.Candidates.Where(c => c.IsPlaybackDevice).ToList();
            bool showVmicSection = ov.Kind == OverlayKind.AddDestination ||
                vmics.Count > 0 ||
                ov.LoadFailures.HasFlag(CatalogLoadFailure.VirtualMics) ||
                reselectTarget?.Kind == DestinationKind.VirtualMic;

            if (showVmicSection)
            {
                AddOverlaySectionHeader("仮想マイク");
                if (vmics.Count == 0)
                {
                    AddOverlayEmptyText(ov.LoadFailures.HasFlag(CatalogLoadFailure.VirtualMics)
                        ? DestinationValidator.VirtualMicQueryFailedMessage
                        : DestinationValidator.VirtualMicNotFoundMessage);
                }
                else
                {
                    foreach (OverlayCandidateSnapshot c in vmics)
                        OverlayBodyPanel.Children.Add(CreateCandidateRow(c, Icons.VirtualMicArrow, actionLabel));
                }
            }

            if (reselectTarget?.Kind == DestinationKind.Ear)
            {
                AddOverlaySectionHeader("再生機器（モニター出力）");
                Border advisory = CreateOverlayEarOverlapAdvisoryBanner(
                    out TextBlock advisoryText,
                    out Button openVolumeMixerBtn,
                    out TextBlock launchErrorText);
                overlayEarOverlapAdvisory = advisory;
                overlayEarOverlapAdvisoryText = advisoryText;
                overlayOpenVolumeMixerButton = openVolumeMixerBtn;
                overlayEarOverlapErrorText = launchErrorText;
                UpdateVolumeMixerLaunchErrorUi();
                OverlayBodyPanel.Children.Add(advisory);

                if (ears.Count == 0)
                {
                    AddOverlayEmptyText(ov.LoadFailures.HasFlag(CatalogLoadFailure.PlaybackDevices)
                        ? "再生機器の一覧を取得できませんでした。"
                        : "再生機器が見つかりませんでした。");
                }
                else
                {
                    foreach (OverlayCandidateSnapshot c in ears)
                        OverlayBodyPanel.Children.Add(CreateCandidateRow(c, Icons.Headphones, actionLabel));
                }
            }
        }
    }

    private Border CreateOverlayBanner(string message, bool isError)
    {
        var text = new TextBlock
        {
            Text = message,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        text.SetResourceReference(TextBlock.FontSizeProperty, "FontSmall");
        text.SetResourceReference(TextBlock.ForegroundProperty, isError ? "MuteBrush" : "WarnBrush");

        var border = new Border
        {
            Margin = new Thickness(20, 6, 20, 6),
            Padding = new Thickness(12, 8, 12, 8),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Child = text
        };
        border.SetResourceReference(Border.BackgroundProperty, isError ? "PinkBrush" : "GoldBrush");
        border.SetResourceReference(Border.BorderBrushProperty, isError ? "MuteBrush" : "WarnBrush");
        return border;
    }

    private static Border CreateOverlayInfoBanner(string message, out TextBlock textBlock)
    {
        var text = new TextBlock
        {
            Text = message,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        text.SetResourceReference(TextBlock.FontSizeProperty, "FontSmall");
        text.SetResourceReference(TextBlock.ForegroundProperty, "BannerFgBrush");
        AutomationProperties.SetName(text, message);
        textBlock = text;

        var border = new Border
        {
            Margin = new Thickness(20, 4, 20, 8),
            Padding = new Thickness(12, 8, 12, 8),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Child = text
        };
        border.SetResourceReference(Border.BackgroundProperty, "BannerBgBrush");
        border.SetResourceReference(Border.BorderBrushProperty, "BannerEdgeBrush");
        return border;
    }

    internal static void PopulateEarOverlapAdvisoryText(TextBlock textBlock)
    {
        textBlock.Inlines.Clear();
        textBlock.Inlines.Add(new Run(DestinationValidator.EarOverlapAdvisoryPrefix));

        var path = new System.Windows.Shapes.Path
        {
            Data = Icons.Headphones,
            Stretch = Stretch.None,
            StrokeThickness = 1.8,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            IsHitTestVisible = false
        };
        path.SetBinding(System.Windows.Shapes.Shape.StrokeProperty, new System.Windows.Data.Binding(nameof(TextBlock.Foreground))
        {
            Source = textBlock
        });

        var icon = new Viewbox
        {
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(2, 0, 2, 0),
            IsHitTestVisible = false,
            Child = new Canvas
            {
                Width = 24,
                Height = 24,
                Children = { path }
            }
        };
        var sizeBinding = new System.Windows.Data.Binding(nameof(TextBlock.FontSize))
        {
            Source = textBlock
        };
        icon.SetBinding(FrameworkElement.WidthProperty, sizeBinding);
        icon.SetBinding(FrameworkElement.HeightProperty, sizeBinding);
        AutomationProperties.SetName(icon, "リスニングボタン");
        textBlock.Inlines.Add(new InlineUIContainer(icon)
        {
            BaselineAlignment = BaselineAlignment.Center
        });

        textBlock.Inlines.Add(new Run(DestinationValidator.EarOverlapAdvisorySuffix));
        AutomationProperties.SetName(textBlock, DestinationValidator.EarOverlapAdvisoryText);
    }

    private Border CreateOverlayEarOverlapAdvisoryBanner(
        out TextBlock textBlock,
        out Button openButton,
        out TextBlock errorTextBlock)
    {
        var text = new TextBlock
        {
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        text.SetResourceReference(TextBlock.FontSizeProperty, "FontSmall");
        text.SetResourceReference(TextBlock.ForegroundProperty, "BannerFgBrush");
        PopulateEarOverlapAdvisoryText(text);
        textBlock = text;

        var button = new Button
        {
            Content = "音量ミキサーを開く",
            Padding = new Thickness(10, 0, 10, 0),
            Margin = new Thickness(0, 8, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            ToolTip = "Windowsの音量ミキサーを開きます"
        };
        button.SetResourceReference(StyleProperty, "MixButtonStyle");
        button.SetResourceReference(Control.ForegroundProperty, "InkBrush");
        AutomationProperties.SetName(button, "Windowsの音量ミキサーを開く");
        button.GotKeyboardFocus += (_, _) => button.BringIntoView();
        button.Click += OnOpenVolumeMixerClick;
        openButton = button;

        var errorText = new TextBlock
        {
            Visibility = Visibility.Collapsed,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0)
        };
        errorText.SetResourceReference(TextBlock.FontSizeProperty, "FontSmall");
        errorText.SetResourceReference(TextBlock.ForegroundProperty, "MuteBrush");
        errorTextBlock = errorText;

        var stack = new StackPanel();
        stack.Children.Add(text);
        stack.Children.Add(button);
        stack.Children.Add(errorText);

        var border = new Border
        {
            Margin = new Thickness(20, 4, 20, 8),
            Padding = new Thickness(12, 8, 12, 8),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Child = stack
        };
        border.SetResourceReference(Border.BackgroundProperty, "BannerBgBrush");
        border.SetResourceReference(Border.BorderBrushProperty, "BannerEdgeBrush");
        return border;
    }

    internal static bool IsHearingAppAudioInEar(AppSnapshot snap)
    {
        if (snap.Mode is not (AppMode.Checking or AppMode.Sending))
            return false;

        DestinationSnapshot? ear = snap.Destinations.FirstOrDefault(d => d.Kind == DestinationKind.Ear);
        if (ear is null ||
            !ear.Target.IsAssigned ||
            ear.RuntimeState is CaptureState.Lost or CaptureState.Failed ||
            ear.ColumnMuted)
        {
            return false;
        }

        if (snap.Listening.Kind == ListeningKind.Cell)
        {
            SourceSnapshot? src = snap.Sources.FirstOrDefault(s => s.Id == snap.Listening.SourceId);
            return src is not null &&
                src.Kind == SourceKind.App &&
                src.Target.IsAssigned &&
                src.RuntimeState is not (CaptureState.Lost or CaptureState.Failed);
        }

        int targetDestId = snap.Listening.Kind == ListeningKind.Destination
            ? snap.Listening.DestinationId
            : ear.Id;
        DestinationSnapshot? targetDest = snap.Destinations.FirstOrDefault(d => d.Id == targetDestId);
        if (targetDest is null || targetDest.ColumnMuted)
            return false;

        foreach (SourceSnapshot s in snap.Sources)
        {
            if (s.Kind != SourceKind.App ||
                !s.Target.IsAssigned ||
                s.RuntimeState is CaptureState.Lost or CaptureState.Failed)
            {
                continue;
            }

            if (snap.Cells.TryGetValue((s.Id, targetDestId), out CellSnapshot? cell) && !cell.EffectivelyMuted)
                return true;
        }

        return false;
    }

    private void AddOverlaySectionHeader(string title)
    {
        var tb = new TextBlock
        {
            Text = title,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(20, 12, 20, 4)
        };
        tb.SetResourceReference(TextBlock.FontSizeProperty, "FontSmall");
        tb.SetResourceReference(TextBlock.ForegroundProperty, "SubBrush");
        OverlayBodyPanel.Children.Add(tb);
    }

    private void AddOverlayEmptyText(string text)
    {
        var tb = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(20, 6, 20, 10)
        };
        tb.SetResourceReference(TextBlock.FontSizeProperty, "FontSmall");
        tb.SetResourceReference(TextBlock.ForegroundProperty, "SubBrush");
        OverlayBodyPanel.Children.Add(tb);
    }

    private Border CreateCandidateRow(OverlayCandidateSnapshot cand, Geometry icon, string actionLabel)
    {
        var grid = new Grid { Margin = new Thickness(20, 8, 20, 8), MinHeight = 42 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        Viewbox iconEl = Icons.CreateResourceBound(icon, "SubBrush", "IconSizeMedium");
        Grid.SetColumn(iconEl, 0);
        grid.Children.Add(iconEl);

        var textPanel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var nameTb = new TextBlock
        {
            Text = cand.DisplayName,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        nameTb.SetResourceReference(TextBlock.FontSizeProperty, "FontBody");
        nameTb.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");
        textPanel.Children.Add(nameTb);

        string? detail = cand.DetailText;
        if (!cand.CanSelect && !cand.IsAlreadyAdded && !string.IsNullOrEmpty(cand.DisabledReason))
            detail = string.IsNullOrEmpty(detail) ? cand.DisabledReason : $"{detail}・{cand.DisabledReason}";

        if (!string.IsNullOrEmpty(detail))
        {
            var detailTb = new TextBlock
            {
                Text = detail,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0)
            };
            detailTb.SetResourceReference(TextBlock.FontSizeProperty, "FontSmall");
            detailTb.SetResourceReference(TextBlock.ForegroundProperty, "SubBrush");
            textPanel.Children.Add(detailTb);
        }

        Grid.SetColumn(textPanel, 2);
        grid.Children.Add(textPanel);

        if (cand.IsAlreadyAdded)
        {
            var doneTb = new TextBlock
            {
                Text = "追加済み",
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            doneTb.SetResourceReference(TextBlock.FontSizeProperty, "FontSmall");
            doneTb.SetResourceReference(TextBlock.ForegroundProperty, "SubBrush");
            Grid.SetColumn(doneTb, 4);
            grid.Children.Add(doneTb);
        }
        else
        {
            var btn = new Button
            {
                Content = actionLabel,
                MinWidth = 66,
                IsEnabled = cand.CanSelect,
                ToolTip = cand.CanSelect ? $"{cand.DisplayName}を{actionLabel}" : cand.DisabledReason,
                Cursor = Cursors.Hand
            };
            btn.SetResourceReference(StyleProperty, "HeaderButtonStyle");
            btn.MinHeight = 32;
            AutomationProperties.SetName(btn, $"{cand.DisplayName}を{actionLabel}");
            string key = cand.CandidateKey;
            btn.GotKeyboardFocus += (_, _) =>
                controller.SetFocus(new FocusTarget(FocusArea.OverlayCandidate, CandidateKey: key));
            btn.Click += (_, _) =>
            {
                controller.SelectOverlayCandidate(key);
                ApplySnapshot(controller.GetSnapshot());
                SyncWpfKeyboardFocusToSnapshot();
            };
            overlayCandidateButtons[key] = btn;
            Grid.SetColumn(btn, 4);
            grid.Children.Add(btn);
        }

        var border = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = grid
        };
        border.SetResourceReference(Border.BorderBrushProperty, "EdgeBrush");
        return border;
    }

    // --- In-Window Save Preset As Overlay (keeps StopAll clickable) ---
    internal void OpenSaveAsOverlay(string initialName)
    {
        AppSnapshot snap = controller.GetSnapshot();
        if (snap.Mode == AppMode.Error || snap.Overlay.IsOpen)
            return;

        preSaveAsFocus = snap.Focus;
        isSaveAsOverlayOpen = true;
        controller.SetExternalOverlayOpen(true);
        lastRenderedOverlay = null;
        overlayCandidateButtons.Clear();
        overlayAutoReduceButton = null;
        overlayThemeButtons.Clear();
        overlayThemeErrorBanner = null;
        overlayThemeErrorText = null;
        overlayHighContrastNote = null;
        overlayEarOverlapAdvisory = null;
        overlayEarOverlapAdvisoryText = null;
        overlayOpenVolumeMixerButton = null;
        overlayEarOverlapErrorText = null;
        overlayPreviewNoticeBanner = null;
        overlayPreviewNoticeText = null;
        OverlayBodyPanel.Children.Clear();

        OverlayTitleText.Text = "プリセットを別名で保存";
        OverlayRefreshButton.Visibility = Visibility.Collapsed;
        OverlayFooterHintText.Text = "［すべて停止］はいつでも、［送信を停止］は送信中に使えます。";
        OverlayCloseButton.SetResourceReference(StyleProperty, "HeaderButtonStyle");

        var body = new StackPanel { Margin = new Thickness(20, 14, 20, 14) };
        var prompt = new TextBlock
        {
            Text = "プリセットの名前を入力してください。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        };
        prompt.SetResourceReference(TextBlock.FontSizeProperty, "FontBody");
        prompt.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");
        body.Children.Add(prompt);

        var input = new TextBox
        {
            Text = initialName,
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 0, 0, 14)
        };
        InputMethod.SetIsInputMethodEnabled(input, true);
        input.SetResourceReference(Control.FontSizeProperty, "FontBody");
        input.SetResourceReference(Control.BackgroundProperty, "HeadBrush");
        input.SetResourceReference(Control.ForegroundProperty, "InkBrush");
        input.SetResourceReference(Control.BorderBrushProperty, "EdgeBrush");
        input.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                ConfirmSaveAsOverlay();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                CloseSaveAsOverlayInternal(restoreFocus: true);
                e.Handled = true;
            }
        };
        saveAsInputBox = input;
        body.Children.Add(input);

        var saveBtn = new Button
        {
            Content = "保存する",
            HorizontalAlignment = HorizontalAlignment.Right,
            MinWidth = 104,
            Cursor = Cursors.Hand
        };
        saveBtn.SetResourceReference(StyleProperty, "PrimaryButtonStyle");
        saveBtn.Click += (_, _) => ConfirmSaveAsOverlay();
        saveAsConfirmButton = saveBtn;
        body.Children.Add(saveBtn);

        OverlayBodyPanel.Children.Add(body);
        OverlayVeil.Visibility = Visibility.Visible;

        ApplySnapshot(controller.GetSnapshot());
        if (IsActive || IsKeyboardFocusWithin || AllowFocusSyncForTests)
        {
            input.Focus();
            input.SelectAll();
        }
    }

    private void ConfirmSaveAsOverlay()
    {
        string name = saveAsInputBox?.Text.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(name))
            return;

        CloseSaveAsOverlayInternal(restoreFocus: true);
        _ = controller.SavePresetAsync(name).ContinueWith(
            _ => Dispatcher.BeginInvoke(() => ApplySnapshot(controller.GetSnapshot())),
            TaskScheduler.Default);
    }

    private void CloseSaveAsOverlayInternal(bool restoreFocus)
    {
        if (!isSaveAsOverlayOpen)
            return;

        isSaveAsOverlayOpen = false;
        controller.SetExternalOverlayOpen(false);
        saveAsInputBox = null;
        saveAsConfirmButton = null;
        OverlayBodyPanel.Children.Clear();
        OverlayVeil.Visibility = Visibility.Collapsed;
        lastRenderedOverlay = null;

        if (restoreFocus)
        {
            controller.SetFocus(preSaveAsFocus);
            ApplySnapshot(controller.GetSnapshot());
            if (IsActive || IsKeyboardFocusWithin || AllowFocusSyncForTests)
                SyncWpfKeyboardFocusToSnapshot();
        }
    }

    private void AnnounceImportantTransitions(AppSnapshot snap, AppSnapshot? prev)
    {
        if (prev is null)
            return;

        // 1. Error entered (Assertive; never duplicated to Polite)
        if (prev.Mode != AppMode.Error && snap.Mode == AppMode.Error)
        {
            string errorStatus = FormatDisplayStatusText(snap.StatusText);
            string detail = snap.ErrorMessage ?? "エラーが発生しました。";
            string msg = detail.StartsWith(errorStatus, StringComparison.Ordinal)
                ? detail
                : $"{errorStatus}。{detail}";
            if (snap.HasUnconfirmedInputs && !msg.Contains(UnconfirmedInputsGuidance, StringComparison.Ordinal))
                msg = JoinJapaneseAnnouncements([msg, UnconfirmedInputsGuidance]);
            RaiseLiveAnnouncement(msg, assertive: true);
            return;
        }

        // 2. Combine all newly lost/failed sources and destinations and unconfirmed input warnings so none are dropped.
        var lossMessages = new List<string>();
        foreach (SourceSnapshot s in snap.Sources)
        {
            SourceSnapshot? old = prev.Sources.FirstOrDefault(x => x.Id == s.Id);
            if (old is not null &&
                old.RuntimeState is not (CaptureState.Lost or CaptureState.Failed) &&
                s.RuntimeState is CaptureState.Lost or CaptureState.Failed)
            {
                lossMessages.Add($"{s.Name}は{s.StatusText ?? "利用できなくなりました"}");
            }
        }
        foreach (DestinationSnapshot d in snap.Destinations)
        {
            DestinationSnapshot? old = prev.Destinations.FirstOrDefault(x => x.Id == d.Id);
            if (old is not null &&
                old.RuntimeState is not (CaptureState.Lost or CaptureState.Failed) &&
                d.RuntimeState is CaptureState.Lost or CaptureState.Failed)
            {
                lossMessages.Add(d.ReceiverEndedNotice ?? $"{d.Name}は{d.StatusText ?? "利用できなくなりました"}");
            }
        }
        if (!prev.HasUnconfirmedInputs && snap.HasUnconfirmedInputs)
            lossMessages.Add(UnconfirmedInputsGuidance);
        if (lossMessages.Count > 0)
            RaiseLiveAnnouncement(JoinJapaneseAnnouncements(lossMessages), assertive: true);

        // 3-7. Collect all Polite announcements occurring in this tick so none are dropped.
        // Skip status-text transitions while remaining in Error (e.g. Error+IsStopping -> Error) to avoid double-announcing with Assertive.
        var politeMessages = new List<string>();
        string prevDisplayStatus = FormatDisplayStatusText(prev.StatusText);
        string currentDisplayStatus = FormatDisplayStatusText(snap.StatusText);
        if (currentDisplayStatus != prevDisplayStatus && snap.Mode != AppMode.Error)
            politeMessages.Add(currentDisplayStatus);
        if (RecordingAnnouncement(snap, prev) is { } recordingMessage && snap.Mode != AppMode.Error)
            politeMessages.Add(recordingMessage);

        var srcNames = snap.Sources.ToDictionary(s => s.Id, s => s.Name);
        var dstNames = snap.Destinations.ToDictionary(d => d.Id, d => d.Name);

        foreach (((int sid, int did), CellSnapshot cell) in snap.Cells)
        {
            bool hadBefore = prev.Cells.TryGetValue((sid, did), out CellSnapshot? oldCell) && oldCell.HasSelfLoopbackWarning;
            if (!hadBefore && cell.HasSelfLoopbackWarning)
            {
                string sName = srcNames.GetValueOrDefault(sid, "音源");
                string dName = dstNames.GetValueOrDefault(did, "送り先");
                politeMessages.Add(dName.EndsWith("へ", StringComparison.Ordinal)
                    ? $"注意：{sName}の音が{dName}戻ります"
                    : $"注意：{sName}の音が{dName}へ戻ります");
            }
        }

        bool hadParentChild = prev.Sources.Any(s => s.HasParentChildWarning);
        bool hasParentChild = snap.Sources.Any(s => s.HasParentChildWarning);
        if (!hadParentChild && hasParentChild)
            politeMessages.Add("注意：親子関係にあるアプリが両方選ばれており、同じ音が2回入るおそれがあります");

        // 録音終了は上の緊急通知で一度だけ読む。別の終了列の案内に戻ったときも再読しない。
        if (!string.IsNullOrEmpty(snap.Notice) &&
            (snap.Notice != prev.Notice || snap.NoticeVersion != prev.NoticeVersion) &&
            !snap.Destinations.Any(d => d.ReceiverEndedNotice == snap.Notice) &&
            ShouldAnnounceNotice(snap))
            politeMessages.Add(snap.Notice);
        else if (snap.CanUndo && snap.UndoText != prev.UndoText && !string.IsNullOrEmpty(snap.UndoText))
            politeMessages.Add($"{snap.UndoText}。元に戻すことができます。");

        foreach (DestinationSnapshot d in snap.Destinations)
        {
            if (d.RuntimeState == CaptureState.Starting &&
                d.WaitReason == OutputWaitReason.WaitingForCapture &&
                !string.IsNullOrEmpty(d.StatusText))
            {
                DestinationSnapshot? old = prev.Destinations.FirstOrDefault(x => x.Id == d.Id);
                if (old is null || old.RuntimeState != CaptureState.Starting || old.WaitReason != OutputWaitReason.WaitingForCapture)
                    politeMessages.Add($"{d.Name}：{d.StatusText}");
            }
        }

        if (!IsHearingAppAudioInEar(prev) && IsHearingAppAudioInEar(snap) && !earOverlapDismissedForCurrentSession)
            politeMessages.Add(DestinationValidator.EarOverlapAdvisoryText);

        if (politeMessages.Count > 0)
            RaiseLiveAnnouncement(JoinJapaneseAnnouncements(politeMessages), assertive: false);
    }

    private static string JoinJapaneseAnnouncements(List<string> parts)
    {
        if (parts.Count == 1)
            return parts[0];

        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < parts.Count; i++)
        {
            string part = parts[i].Trim();
            if (part.Length == 0)
                continue;
            if (sb.Length > 0 && sb[^1] != '。')
                sb.Append('。');
            sb.Append(part);
        }
        return sb.ToString();
    }

    private void RaiseLiveAnnouncement(string text, bool assertive)
    {
        if (assertive)
        {
            AssertiveAnnouncementCountForTests++;
            LastAssertiveAnnouncementForTests = text;
        }
        else
        {
            PoliteAnnouncementCountForTests++;
            LastPoliteAnnouncementForTests = text;
        }

        TextBlock target = assertive ? AssertiveLiveRegion : PoliteLiveRegion;
        target.Text = text;
        if (UIElementAutomationPeer.FromElement(target) is AutomationPeer peer)
            peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        else if (UIElementAutomationPeer.CreatePeerForElement(target) is AutomationPeer created)
            created.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    // --- Body-Driven Scroll Synchronization ---
    private void OnBodyScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        UpdateHeaderScrollbarGutters();

        syncingScrollFromBody = true;
        try
        {
            if (Math.Abs(DestHeaderScrollViewer.HorizontalOffset - BodyScrollViewer.HorizontalOffset) > 0.1)
                DestHeaderScrollViewer.ScrollToHorizontalOffset(BodyScrollViewer.HorizontalOffset);
            if (Math.Abs(SourceHeaderScrollViewer.VerticalOffset - BodyScrollViewer.VerticalOffset) > 0.1)
                SourceHeaderScrollViewer.ScrollToVerticalOffset(BodyScrollViewer.VerticalOffset);
        }
        finally
        {
            syncingScrollFromBody = false;
        }
    }

    private void OnSourceHeaderScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (syncingScrollFromBody)
            return;
        if (Math.Abs(SourceHeaderScrollViewer.VerticalOffset - BodyScrollViewer.VerticalOffset) > 0.1)
            SourceHeaderScrollViewer.ScrollToVerticalOffset(BodyScrollViewer.VerticalOffset);
    }

    private void OnDestHeaderScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (syncingScrollFromBody)
            return;
        if (Math.Abs(DestHeaderScrollViewer.HorizontalOffset - BodyScrollViewer.HorizontalOffset) > 0.1)
            DestHeaderScrollViewer.ScrollToHorizontalOffset(BodyScrollViewer.HorizontalOffset);
    }

    private void OnSourceHeaderPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        double step = e.Delta * (48.0 / 120.0);
        double next = Math.Clamp(BodyScrollViewer.VerticalOffset - step, 0, BodyScrollViewer.ScrollableHeight);
        BodyScrollViewer.ScrollToVerticalOffset(next);
        e.Handled = true;
    }

    private void OnDestHeaderPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        double step = e.Delta * (48.0 / 120.0);
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            double nextX = Math.Clamp(BodyScrollViewer.HorizontalOffset - step, 0, BodyScrollViewer.ScrollableWidth);
            BodyScrollViewer.ScrollToHorizontalOffset(nextX);
        }
        else
        {
            double nextY = Math.Clamp(BodyScrollViewer.VerticalOffset - step, 0, BodyScrollViewer.ScrollableHeight);
            BodyScrollViewer.ScrollToVerticalOffset(nextY);
        }
        e.Handled = true;
    }

    private void OnSourceHeaderRequestBringIntoView(object sender, RequestBringIntoViewEventArgs e)
    {
        e.Handled = true;
        if (e.TargetObject is FrameworkElement target)
            ScrollBodyVerticallyToElement(target, SourceHeaderGrid);
    }

    private void OnDestHeaderRequestBringIntoView(object sender, RequestBringIntoViewEventArgs e)
    {
        e.Handled = true;
        if (e.TargetObject is FrameworkElement target)
            ScrollBodyHorizontallyToElement(target, DestHeaderGrid);
    }

    private void ScrollBodyVerticallyToElement(FrameworkElement target, Visual container)
    {
        if (!target.IsDescendantOf(container))
            return;

        Point topLeft = target.TransformToAncestor(container).Transform(new Point(0, 0));
        double itemTop = topLeft.Y;
        double itemBottom = itemTop + target.ActualHeight;
        double viewTop = BodyScrollViewer.VerticalOffset;
        double viewBottom = viewTop + BodyScrollViewer.ViewportHeight;

        if (itemTop < viewTop)
            BodyScrollViewer.ScrollToVerticalOffset(itemTop);
        else if (itemBottom > viewBottom && BodyScrollViewer.ViewportHeight > 0)
            BodyScrollViewer.ScrollToVerticalOffset(Math.Clamp(itemBottom - BodyScrollViewer.ViewportHeight, 0, BodyScrollViewer.ScrollableHeight));
    }

    private void ScrollBodyHorizontallyToElement(FrameworkElement target, Visual container)
    {
        if (!target.IsDescendantOf(container))
            return;

        Point topLeft = target.TransformToAncestor(container).Transform(new Point(0, 0));
        double itemLeft = topLeft.X;
        double itemRight = itemLeft + target.ActualWidth;
        double viewLeft = BodyScrollViewer.HorizontalOffset;
        double viewRight = viewLeft + BodyScrollViewer.ViewportWidth;

        if (itemLeft < viewLeft)
            BodyScrollViewer.ScrollToHorizontalOffset(itemLeft);
        else if (itemRight > viewRight && BodyScrollViewer.ViewportWidth > 0)
            BodyScrollViewer.ScrollToHorizontalOffset(Math.Clamp(itemRight - BodyScrollViewer.ViewportWidth, 0, BodyScrollViewer.ScrollableWidth));
    }

    // --- Header & Overlay Button Handlers ---
    private void MoveFocusToStopAllIfAllowed(AppSnapshot snap)
    {
        if (snap.Mode == AppMode.Error ||
            StopAllButton.Visibility != Visibility.Visible ||
            !StopAllButton.IsEnabled)
        {
            return;
        }

        controller.SetFocus(new FocusTarget(FocusArea.StopAllButton));
        if (IsActive || IsKeyboardFocusWithin || AllowFocusSyncForTests)
        {
            StopAllButton.Focus();
            StopAllButton.BringIntoView();
        }
    }

    private void OnPreviewMeterClick(object sender, RoutedEventArgs e)
    {
        AppSnapshot before = controller.GetSnapshot();
        if (before.Mode == AppMode.Preview)
        {
            controller.StopAll();
            AppSnapshot after = controller.GetSnapshot();
            ApplySnapshot(after);
            if (after.Mode != AppMode.Error)
                MoveFocusToStopAllIfAllowed(after);
            return;
        }

        controller.StartPreview();
        AppSnapshot started = controller.GetSnapshot();
        ApplySnapshot(started);
        if (started.Mode == AppMode.Preview &&
            PreviewMeterButton.Visibility == Visibility.Visible &&
            PreviewMeterButton.IsEnabled &&
            (IsActive || IsKeyboardFocusWithin || AllowFocusSyncForTests))
        {
            PreviewMeterButton.Focus();
            PreviewMeterButton.BringIntoView();
        }
    }

    private void OnStartCheckClick(object sender, RoutedEventArgs e)
    {
        controller.StartCheck();
        AppSnapshot after = controller.GetSnapshot();
        ApplySnapshot(after);
        if (after.Mode != AppMode.Error &&
            (StartCheckButton.Visibility != Visibility.Visible || !StartCheckButton.IsEnabled))
        {
            MoveFocusToStopAllIfAllowed(after);
        }
    }

    private void OnStartSendClick(object sender, RoutedEventArgs e)
    {
        controller.StartSend();
        AppSnapshot after = controller.GetSnapshot();
        ApplySnapshot(after);
        if (after.Mode != AppMode.Error &&
            (StartSendButton.Visibility != Visibility.Visible || !StartSendButton.IsEnabled))
        {
            MoveFocusToStopAllIfAllowed(after);
        }
    }

    private void OnStopSendClick(object sender, RoutedEventArgs e)
    {
        controller.StopSend();
        ApplySnapshot(controller.GetSnapshot());
        SyncWpfKeyboardFocusToSnapshot();
    }

    private void OnStopAllClick(object sender, RoutedEventArgs e)
    {
        controller.StopAll();
        ApplySnapshot(controller.GetSnapshot());
    }

    private void OnReturnToStoppedClick(object sender, RoutedEventArgs e)
    {
        controller.ReturnToStoppedFromError();
        ApplySnapshot(controller.GetSnapshot());
        SyncWpfKeyboardFocusToSnapshot();
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        controller.OpenSettingsOverlay();
        ApplySnapshot(controller.GetSnapshot());
        SyncWpfKeyboardFocusToSnapshot();
    }

    private void OnAddSourceClick(object sender, RoutedEventArgs e)
    {
        controller.OpenAddSourceOverlay();
        ApplySnapshot(controller.GetSnapshot());
    }

    private void OnAddDestinationClick(object sender, RoutedEventArgs e)
    {
        controller.OpenAddDestinationOverlay();
        ApplySnapshot(controller.GetSnapshot());
    }

    private void OnOverlayRefreshClick(object sender, RoutedEventArgs e)
    {
        controller.RefreshOverlay();
        ApplySnapshot(controller.GetSnapshot());
    }

    private void OnOverlayCloseClick(object sender, RoutedEventArgs e)
    {
        if (isSaveAsOverlayOpen)
        {
            CloseSaveAsOverlayInternal(restoreFocus: true);
            return;
        }

        controller.CloseOverlay();
        ApplySnapshot(controller.GetSnapshot());
        SyncWpfKeyboardFocusToSnapshot();
    }

    private void OnOverlayBackdropClick(object sender, MouseButtonEventArgs e)
    {
        // Overlays close only via [閉じる] or Esc (m3-ui.md); swallow clicks so they never reach the table behind.
        e.Handled = true;
    }

    private void OnOverlayCardMouseDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    private void OnUndoClick(object sender, RoutedEventArgs e)
    {
        controller.Undo();
        ApplySnapshot(controller.GetSnapshot());
        SyncWpfKeyboardFocusToSnapshot();
    }

    private void OnDismissHeadphoneClick(object sender, RoutedEventArgs e)
    {
        controller.DismissHeadphoneWarning();
        ApplySnapshot(controller.GetSnapshot());
    }

    private void OnOpenVolumeMixerClick(object sender, RoutedEventArgs e)
    {
        bool fromOverlay = ReferenceEquals(sender, overlayOpenVolumeMixerButton);
        OpenVolumeMixer(fromOverlay);
    }

    internal bool OpenVolumeMixer(bool fromOverlay = false)
    {
        SystemSettingsLaunchResult result = systemSettingsLauncher.OpenVolumeMixer();
        if (result.Succeeded)
        {
            volumeMixerLaunchErrorNotice = null;
            UpdateVolumeMixerLaunchErrorUi();
            return true;
        }

        volumeMixerLaunchErrorNotice = VolumeMixerOpenFailedMessage;
        UpdateVolumeMixerLaunchErrorUi();
        if (fromOverlay || overlayEarOverlapErrorText is not null)
            overlayEarOverlapErrorText?.BringIntoView();
        else if (EarOverlapBanner.Visibility == Visibility.Visible)
            EarOverlapLaunchErrorText.BringIntoView();
        RaiseLiveAnnouncement(VolumeMixerOpenFailedMessage, assertive: false);
        return false;
    }

    private void UpdateVolumeMixerLaunchErrorUi()
    {
        bool hasError = !string.IsNullOrEmpty(volumeMixerLaunchErrorNotice);
        string text = volumeMixerLaunchErrorNotice ?? string.Empty;
        bool showOnOverlay = overlayEarOverlapErrorText is not null;

        bool showOnBanner = hasError && !showOnOverlay;
        EarOverlapLaunchErrorText.Text = showOnBanner ? text : string.Empty;
        EarOverlapLaunchErrorText.Visibility = showOnBanner ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(EarOverlapLaunchErrorText, showOnBanner ? text : string.Empty);

        if (overlayEarOverlapErrorText is not null)
        {
            overlayEarOverlapErrorText.Text = hasError ? text : string.Empty;
            overlayEarOverlapErrorText.Visibility = hasError ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetName(overlayEarOverlapErrorText, hasError ? text : string.Empty);
        }
    }

    private void OnDismissEarOverlapClick(object sender, RoutedEventArgs e)
    {
        bool hadFocus = ReferenceEquals(Keyboard.FocusedElement, DismissEarOverlapButton) ||
            ReferenceEquals(Keyboard.FocusedElement, OpenVolumeMixerButton) ||
            EarOverlapBanner.IsKeyboardFocusWithin;
        earOverlapDismissedForCurrentSession = true;
        volumeMixerLaunchErrorNotice = null;
        UpdateVolumeMixerLaunchErrorUi();
        if (lastSnapshot is not null)
            UpdateBanners(lastSnapshot, lastSnapshot);
        if (hadFocus && lastSnapshot is not null)
            FocusTableEntry(lastSnapshot);
    }

    internal ContextMenu BuildPresetPickerMenu()
    {
        AppSnapshot snap = controller.GetSnapshot();
        var menu = new ContextMenu();
        if (Application.Current is null)
            menu.Resources.MergedDictionaries.Add(Resources);
        AttachEmergencyStopToMenu(menu);

        if (snap.PresetNames.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = "保存されたプリセットはありません", IsEnabled = false });
        }
        else
        {
            foreach (string name in snap.PresetNames)
            {
                string preset = name;
                var item = new MenuItem
                {
                    Header = preset,
                    IsCheckable = true,
                    IsChecked = string.Equals(snap.PresetName, preset, StringComparison.OrdinalIgnoreCase)
                };
                item.Click += (_, _) =>
                {
                    _ = controller.LoadPresetAsync(preset).ContinueWith(
                        _ => Dispatcher.BeginInvoke(() => ApplySnapshot(controller.GetSnapshot())),
                        TaskScheduler.Default);
                };
                menu.Items.Add(item);
            }
        }

        return menu;
    }

    private void OnPresetPickerClick(object sender, RoutedEventArgs e)
    {
        ContextMenu menu = BuildPresetPickerMenu();
        menu.PlacementTarget = PresetPickerButton;
        menu.IsOpen = true;
    }

    internal ContextMenu BuildPresetSaveMenu()
    {
        AppSnapshot snap = controller.GetSnapshot();
        var menu = new ContextMenu();
        if (Application.Current is null)
            menu.Resources.MergedDictionaries.Add(Resources);
        AttachEmergencyStopToMenu(menu);

        var overwriteItem = new MenuItem
        {
            Header = string.IsNullOrWhiteSpace(snap.PresetName)
                ? "上書き保存"
                : $"「{snap.PresetName}」に上書き保存",
            IsEnabled = !string.IsNullOrWhiteSpace(snap.PresetName)
        };
        overwriteItem.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(snap.PresetName))
            {
                _ = controller.SavePresetAsync(snap.PresetName).ContinueWith(
                    _ => Dispatcher.BeginInvoke(() => ApplySnapshot(controller.GetSnapshot())),
                    TaskScheduler.Default);
            }
        };
        menu.Items.Add(overwriteItem);

        var saveAsItem = new MenuItem { Header = "別名で保存..." };
        saveAsItem.Click += (_, _) => Dispatcher.BeginInvoke(
            DispatcherPriority.Input,
            () => OpenSaveAsOverlay(snap.PresetName ?? string.Empty));
        menu.Items.Add(saveAsItem);

        menu.Items.Add(new Separator());

        var deleteItem = new MenuItem
        {
            Header = string.IsNullOrWhiteSpace(snap.PresetName)
                ? "現在のプリセットを削除"
                : $"「{snap.PresetName}」を削除",
            IsEnabled = !string.IsNullOrWhiteSpace(snap.PresetName)
        };
        deleteItem.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(snap.PresetName))
            {
                _ = controller.DeletePresetAsync(snap.PresetName).ContinueWith(
                    _ => Dispatcher.BeginInvoke(() => ApplySnapshot(controller.GetSnapshot())),
                    TaskScheduler.Default);
            }
        };
        menu.Items.Add(deleteItem);

        return menu;
    }

    private void OnPresetSaveMenuClick(object sender, RoutedEventArgs e)
    {
        ContextMenu menu = BuildPresetSaveMenu();
        menu.PlacementTarget = PresetSaveMenuButton;
        menu.IsOpen = true;
    }

    private void AttachEmergencyStopToMenu(ContextMenu menu)
    {
        menu.PreviewKeyDown += (_, e) =>
        {
            if (SourceHeaderControl.TryHandleMenuEmergencyStop(
                menu,
                e.Key,
                (Keyboard.Modifiers & ModifierKeys.Control) != 0,
                (Keyboard.Modifiers & ModifierKeys.Shift) != 0,
                () =>
                {
                    controller.StopAll();
                    ApplySnapshot(controller.GetSnapshot());
                },
                e.ImeProcessedKey))
            {
                e.Handled = true;
            }
        };
    }

    // --- Keyboard Handling ---
    internal bool IsInlineRenaming =>
        sourceHeaders.Values.Any(s => s.IsRenaming) ||
        destHeaders.Values.Any(d => d.IsRenaming);

    internal FocusedUiTarget ResolveActualFocusTarget(object? focusedElement)
    {
        if (focusedElement is null)
            return new FocusedUiTarget(FocusedUiKind.None);

        if (focusedElement is TextBox)
            return new FocusedUiTarget(FocusedUiKind.TextInput);

        if (ReferenceEquals(focusedElement, AddSourceButton))
            return new FocusedUiTarget(FocusedUiKind.AddSourceButton);

        if (ReferenceEquals(focusedElement, AddDestinationButton))
            return new FocusedUiTarget(FocusedUiKind.AddDestinationButton);

        if (ReferenceEquals(focusedElement, overlayAutoReduceButton))
            return new FocusedUiTarget(FocusedUiKind.OverlayAutoReduceToggle);

        foreach ((ThemePreference pref, RadioButton rb) in overlayThemeButtons)
        {
            if (ReferenceEquals(focusedElement, rb))
                return new FocusedUiTarget(FocusedUiKind.OverlayThemeOption, (int)pref);
        }

        if (focusedElement is TableCellControl cell)
            return new FocusedUiTarget(FocusedUiKind.Cell, cell.SourceId, cell.DestinationId);

        if (focusedElement is SourceHeaderControl sh)
            return sh.IsRenaming
                ? new FocusedUiTarget(FocusedUiKind.TextInput)
                : new FocusedUiTarget(FocusedUiKind.SourceHeader, sh.SourceId);

        if (focusedElement is DestinationHeaderControl dh)
            return dh.IsRenaming
                ? new FocusedUiTarget(FocusedUiKind.TextInput)
                : new FocusedUiTarget(FocusedUiKind.DestinationHeader, dh.DestinationId);

        if (focusedElement is DependencyObject dep)
        {
            if (IsDescendantOf(dep, OverlayCard))
                return new FocusedUiTarget(FocusedUiKind.OverlayOther);
            if (IsDescendantOf(dep, HeaderBar) || IsDescendantOf(dep, ErrorBanner))
                return new FocusedUiTarget(FocusedUiKind.HeaderControl);
            if (IsDescendantOf(dep, FooterBar))
                return new FocusedUiTarget(FocusedUiKind.FooterControl);
        }

        return new FocusedUiTarget(FocusedUiKind.Other);
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        ModifierKeys mods = Keyboard.Modifiers;
        bool ctrl = (mods & ModifierKeys.Control) != 0;
        bool shift = (mods & ModifierKeys.Shift) != 0;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;

        // Route strictly from Keyboard.FocusedElement so unfocused controls never trigger table shortcuts.
        if (DispatchKeyDown(key, ctrl, shift, Keyboard.FocusedElement, isRepeat: e.IsRepeat, imeProcessedKey: e.ImeProcessedKey))
            e.Handled = true;
    }

    private void OnWindowPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (DispatchTextInput(e.Text, Keyboard.FocusedElement))
            e.Handled = true;
    }

    /// <summary>
    /// Full key dispatch entrypoint used directly by OnWindowPreviewKeyDown and automated UI tests.
    /// </summary>
    internal bool DispatchKeyDown(
        Key key,
        bool ctrl,
        bool shift,
        object? actualFocusedElement,
        bool isRepeat = false,
        Key imeProcessedKey = Key.None)
    {
        // 録音の開始や終了で選択中の場所が移っても、押し続けたキーで移った先のボタンを押さない。
        if (isRepeat && key is Key.Enter or Key.Space && actualFocusedElement is Button button &&
            (button == StartRecordButton || button == StopRecordButton || button == StopSendButton || button == StopAllButton))
            return true;

        AppSnapshot snap = controller.GetSnapshot();
        FocusedUiTarget actualFocus = ResolveActualFocusTarget(actualFocusedElement);

        // Handle Region Tab between TopBar, single-stop Table, and Footer.
        if (key == Key.Tab && !ctrl && !snap.Overlay.IsOpen && !isSaveAsOverlayOpen && snap.Mode != AppMode.Error && actualFocus.Kind != FocusedUiKind.TextInput)
        {
            if (TryHandleRegionTab(actualFocusedElement as UIElement, reverse: shift, snap))
                return true;
        }

        RoutedKeyAction action = TableKeyboardRouter.RouteKeyDown(
            key, ctrl, shift, actualFocus, snap.Mode, snap.Overlay.Kind, isSaveAsOverlayOpen, isRepeat, imeProcessedKey);

        return ExecuteRoutedKeyAction(action, actualFocus, snap, actualFocusedElement);
    }

    internal bool DispatchTextInput(string? text, object? actualFocusedElement)
    {
        AppSnapshot snap = controller.GetSnapshot();
        FocusedUiTarget actualFocus = ResolveActualFocusTarget(actualFocusedElement);

        RoutedKeyAction action = TableKeyboardRouter.RouteTextInput(
            text, actualFocus, snap.Mode, snap.Overlay.Kind, isSaveAsOverlayOpen);

        return ExecuteRoutedKeyAction(action, actualFocus, snap, actualFocusedElement);
    }

    private bool ExecuteRoutedKeyAction(
        RoutedKeyAction action,
        FocusedUiTarget actualFocus,
        AppSnapshot snap,
        object? actualFocusedElement = null)
    {
        switch (action.Kind)
        {
            case RoutedKeyActionKind.None:
                return false;

            case RoutedKeyActionKind.Swallow:
                return true;

            case RoutedKeyActionKind.StopAll:
                controller.StopAll();
                ApplySnapshot(controller.GetSnapshot());
                return true;

            case RoutedKeyActionKind.CloseOverlay:
                if (isSaveAsOverlayOpen)
                    CloseSaveAsOverlayInternal(restoreFocus: true);
                else
                {
                    controller.CloseOverlay();
                    ApplySnapshot(controller.GetSnapshot());
                    SyncWpfKeyboardFocusToSnapshot();
                }
                return true;

            case RoutedKeyActionKind.MoveOverlayTab:
                if (isSaveAsOverlayOpen)
                {
                    MoveSaveAsOverlayTab(reverse: action.Shift);
                }
                else if (overlayOpenVolumeMixerButton is { Visibility: Visibility.Visible, IsEnabled: true } ||
                    overlayPickRecordingFolderButton is { IsEnabled: true })
                {
                    MoveOverlayTabWithWindowButtons(reverse: action.Shift, snap, actualFocusedElement);
                }
                else
                {
                    controller.MoveOverlayTab(reverse: action.Shift);
                    ApplySnapshot(controller.GetSnapshot());
                    SyncWpfKeyboardFocusToSnapshot();
                }
                return true;

            case RoutedKeyActionKind.ToggleOverlayAutoReduce:
                controller.SetAutoReduce(!snap.AutoReduce);
                ApplySnapshot(controller.GetSnapshot());
                return true;

            case RoutedKeyActionKind.SelectOverlayThemeOption:
            {
                ThemePreference pref = action.TargetPrimaryId switch
                {
                    1 => ThemePreference.Light,
                    2 => ThemePreference.Dark,
                    _ => ThemePreference.System
                };
                SelectThemePreference(pref, focusOption: true);
                return true;
            }

            case RoutedKeyActionKind.Undo:
                if (controller.HandleTableShortcut("Z", ctrl: true))
                {
                    ApplySnapshot(controller.GetSnapshot());
                    SyncWpfKeyboardFocusToSnapshot();
                    return true;
                }
                return false;

            case RoutedKeyActionKind.MoveTableFocus:
                SyncControllerFocusFromActual(actualFocus);
                controller.MoveTableFocus(action.Arrow);
                ApplySnapshot(controller.GetSnapshot());
                SyncWpfKeyboardFocusToSnapshot();
                return true;

            case RoutedKeyActionKind.OpenHeaderMenu:
                if (actualFocus.Kind == FocusedUiKind.SourceHeader && sourceHeaders.TryGetValue(action.TargetPrimaryId, out SourceHeaderControl? shMenu))
                {
                    shMenu.OpenMenu();
                    return true;
                }
                if (actualFocus.Kind == FocusedUiKind.DestinationHeader && destHeaders.TryGetValue(action.TargetPrimaryId, out DestinationHeaderControl? dhMenu))
                {
                    dhMenu.OpenMenu();
                    return true;
                }
                return false;

            case RoutedKeyActionKind.BeginHeaderRename:
                if (actualFocus.Kind == FocusedUiKind.SourceHeader && sourceHeaders.TryGetValue(action.TargetPrimaryId, out SourceHeaderControl? shRen))
                {
                    shRen.BeginRename();
                    return true;
                }
                if (actualFocus.Kind == FocusedUiKind.DestinationHeader && destHeaders.TryGetValue(action.TargetPrimaryId, out DestinationHeaderControl? dhRen))
                {
                    dhRen.BeginRename();
                    return true;
                }
                return false;

            case RoutedKeyActionKind.TableShortcut:
                // Force controller focus to match the ACTUALLY focused cell/header before dispatching!
                SyncControllerFocusFromActual(actualFocus);
                return HandleMappedTableShortcut(action.ShortcutKey!, action.Shift, action.Ctrl);

            case RoutedKeyActionKind.RegionTab:
                return false;

            default:
                return false;
        }
    }

    private void SyncControllerFocusFromActual(FocusedUiTarget actual)
    {
        FocusTarget? target = actual.Kind switch
        {
            FocusedUiKind.Cell => new FocusTarget(FocusArea.Cell, actual.PrimaryId, actual.SecondaryId),
            FocusedUiKind.SourceHeader => new FocusTarget(FocusArea.SourceHeader, actual.PrimaryId),
            FocusedUiKind.DestinationHeader => new FocusTarget(FocusArea.DestinationHeader, actual.PrimaryId),
            FocusedUiKind.AddSourceButton => new FocusTarget(FocusArea.AddSourceButton),
            FocusedUiKind.AddDestinationButton => new FocusTarget(FocusArea.AddDestinationButton),
            _ => null
        };
        if (target is { } t)
        {
            lastTableFocus = t;
            controller.SetFocus(t);
        }
    }

    private void MoveSaveAsOverlayTab(bool reverse)
    {
        var ring = new List<UIElement>();
        if (saveAsInputBox is not null) ring.Add(saveAsInputBox);
        if (saveAsConfirmButton is not null) ring.Add(saveAsConfirmButton);
        ring.Add(OverlayCloseButton);
        if (StopSendButton.Visibility == Visibility.Visible && StopSendButton.IsEnabled) ring.Add(StopSendButton);
        if (StopAllButton.IsEnabled) ring.Add(StopAllButton);

        if (ring.Count == 0)
            return;

        int idx = ring.FindIndex(el => ReferenceEquals(el, Keyboard.FocusedElement));
        int next = idx < 0
            ? (reverse ? ring.Count - 1 : 0)
            : (reverse ? (idx - 1 + ring.Count) % ring.Count : (idx + 1) % ring.Count);
        ring[next].Focus();
    }

    // コントローラーが知らない画面側のボタンも含めて、Tabで一巡する。
    private void MoveOverlayTabWithWindowButtons(bool reverse, AppSnapshot snap, object? actualFocusedElement)
    {
        var ring = new List<(UIElement Element, FocusTarget? Target)>();
        if (OverlayRefreshButton.Visibility == Visibility.Visible && OverlayRefreshButton.IsEnabled)
            ring.Add((OverlayRefreshButton, new FocusTarget(FocusArea.OverlayRefreshButton)));

        if (overlayAutoReduceButton is not null)
            ring.Add((overlayAutoReduceButton, new FocusTarget(FocusArea.OverlayAutoReduceToggle)));
        if (overlayThemeButtons.TryGetValue(currentThemePreference, out RadioButton? themeButton))
            ring.Add((themeButton, new FocusTarget(FocusArea.OverlayThemeGroup)));
        if (overlayPickRecordingFolderButton is { IsEnabled: true })
            ring.Add((overlayPickRecordingFolderButton, null));
        if (overlayClearRecordingFolderButton is { IsEnabled: true })
            ring.Add((overlayClearRecordingFolderButton, null));

        foreach (OverlayCandidateSnapshot c in snap.Overlay.Candidates)
        {
            if (c.CanSelect &&
                c.IsVirtualMic &&
                overlayCandidateButtons.TryGetValue(c.CandidateKey, out Button? vmicBtn) &&
                vmicBtn.Visibility == Visibility.Visible &&
                vmicBtn.IsEnabled)
            {
                ring.Add((vmicBtn, new FocusTarget(FocusArea.OverlayCandidate, CandidateKey: c.CandidateKey)));
            }
        }

        if (overlayOpenVolumeMixerButton is { Visibility: Visibility.Visible, IsEnabled: true })
            ring.Add((overlayOpenVolumeMixerButton, null));

        foreach (OverlayCandidateSnapshot c in snap.Overlay.Candidates)
        {
            if (c.CanSelect &&
                c.IsPlaybackDevice &&
                overlayCandidateButtons.TryGetValue(c.CandidateKey, out Button? earBtn) &&
                earBtn.Visibility == Visibility.Visible &&
                earBtn.IsEnabled)
            {
                ring.Add((earBtn, new FocusTarget(FocusArea.OverlayCandidate, CandidateKey: c.CandidateKey)));
            }
        }

        if (OverlayCloseButton.Visibility == Visibility.Visible && OverlayCloseButton.IsEnabled)
            ring.Add((OverlayCloseButton, new FocusTarget(FocusArea.OverlayCloseButton)));
        if (snap.Mode == AppMode.Sending && StopSendButton.Visibility == Visibility.Visible && StopSendButton.IsEnabled)
            ring.Add((StopSendButton, new FocusTarget(FocusArea.StopSendingButton)));
        if (StopAllButton.Visibility == Visibility.Visible && StopAllButton.IsEnabled)
            ring.Add((StopAllButton, new FocusTarget(FocusArea.StopAllButton)));

        if (ring.Count == 0)
            return;

        object? current = actualFocusedElement
            ?? Keyboard.FocusedElement
            ?? (AllowFocusSyncForTests ? FocusManager.GetFocusedElement(this) : null);
        int idx = current is null ? -1 : ring.FindIndex(item => ReferenceEquals(item.Element, current));
        if (idx < 0)
        {
            UIElement? snapshotEl = ResolveFocusElementForSnapshot(snap);
            if (snapshotEl is not null)
                idx = ring.FindIndex(item => ReferenceEquals(item.Element, snapshotEl));
        }

        int next = idx < 0
            ? (reverse ? ring.Count - 1 : 0)
            : (reverse ? (idx - 1 + ring.Count) % ring.Count : (idx + 1) % ring.Count);

        (UIElement nextEl, FocusTarget? nextTarget) = ring[next];
        if (nextTarget is { } target)
            controller.SetFocus(target);

        LastOverlayTabTargetForTests = nextEl;
        nextEl.Focus();
        if (nextEl is FrameworkElement fe)
            fe.BringIntoView();
    }

    /// <summary>
    /// Enforces the 3-region Tab ring: TopBar <-> Table (single Tab stop) <-> Footer.
    /// </summary>
    internal bool TryHandleRegionTab(UIElement? current, bool reverse, AppSnapshot snap)
    {
        List<UIElement> topControls = GetEnabledTopBarTabControls();
        List<UIElement> footerControls = GetEnabledFooterTabControls();

        FocusedUiTarget curTarget = ResolveActualFocusTarget(current);
        bool inTable = curTarget.Kind is FocusedUiKind.Cell or FocusedUiKind.SourceHeader or FocusedUiKind.DestinationHeader or FocusedUiKind.AddSourceButton or FocusedUiKind.AddDestinationButton;

        if (inTable)
        {
            UIElement? dest = reverse
                ? (topControls.LastOrDefault() ?? footerControls.LastOrDefault())
                : (footerControls.FirstOrDefault() ?? topControls.FirstOrDefault());
            if (dest is not null)
            {
                LastRegionTabTargetForTests = dest;
                dest.Focus();
                return true;
            }
            return false;
        }

        int topIdx = current is null ? -1 : topControls.IndexOf(current);
        if (topIdx >= 0)
        {
            if (!reverse && topIdx == topControls.Count - 1)
            {
                FocusTableEntry(snap);
                return true;
            }
            if (reverse && topIdx == 0)
            {
                if (footerControls.Count > 0)
                {
                    LastRegionTabTargetForTests = footerControls[^1];
                    footerControls[^1].Focus();
                }
                else
                {
                    FocusTableEntry(snap);
                }
                return true;
            }
            UIElement nextTop = topControls[reverse ? topIdx - 1 : topIdx + 1];
            LastRegionTabTargetForTests = nextTop;
            nextTop.Focus();
            return true;
        }

        int footIdx = current is null ? -1 : footerControls.IndexOf(current);
        if (footIdx >= 0)
        {
            if (reverse && footIdx == 0)
            {
                FocusTableEntry(snap);
                return true;
            }
            if (!reverse && footIdx == footerControls.Count - 1)
            {
                if (topControls.Count > 0)
                {
                    LastRegionTabTargetForTests = topControls[0];
                    topControls[0].Focus();
                }
                else
                {
                    FocusTableEntry(snap);
                }
                return true;
            }
            UIElement nextFoot = footerControls[reverse ? footIdx - 1 : footIdx + 1];
            LastRegionTabTargetForTests = nextFoot;
            nextFoot.Focus();
            return true;
        }

        return false;
    }

    internal FocusTarget ResolveTableEntryFocus(AppSnapshot snap)
    {
        if (lastTableFocus.Area == FocusArea.Cell && snap.Cells.ContainsKey((lastTableFocus.PrimaryId, lastTableFocus.SecondaryId)))
            return lastTableFocus;
        if (lastTableFocus.Area == FocusArea.SourceHeader && snap.Sources.Any(s => s.Id == lastTableFocus.PrimaryId))
            return lastTableFocus;
        if (lastTableFocus.Area == FocusArea.DestinationHeader && snap.Destinations.Any(d => d.Id == lastTableFocus.PrimaryId))
            return lastTableFocus;

        if (snap.Sources.Count == 0 && !snap.Destinations.Any(d => d.Kind == DestinationKind.VirtualMic))
            return new FocusTarget(FocusArea.AddSourceButton);
        if (snap.Sources.Count > 0 && snap.Destinations.Count > 0)
            return new FocusTarget(FocusArea.Cell, snap.Sources[0].Id, snap.Destinations[0].Id);
        if (snap.Sources.Count > 0)
            return new FocusTarget(FocusArea.SourceHeader, snap.Sources[0].Id);
        return new FocusTarget(FocusArea.DestinationHeader, snap.Destinations[0].Id);
    }

    private void FocusTableEntry(AppSnapshot snap)
    {
        FocusTarget entry = ResolveTableEntryFocus(snap);
        lastTableFocus = entry;
        controller.SetFocus(entry);
        ApplySnapshot(controller.GetSnapshot());
        LastRegionTabTargetForTests = ResolveFocusElementForSnapshot(controller.GetSnapshot());
        SyncWpfKeyboardFocusToSnapshot();
    }

    private List<UIElement> GetEnabledTopBarTabControls()
    {
        var list = new List<UIElement>();
        Button[] candidates =
        [
            PresetPickerButton,
            PresetSaveMenuButton,
            SettingsButton,
            PreviewMeterButton,
            StartCheckButton,
            StartRecordButton,
            StopRecordButton,
            StartSendButton,
            StopSendButton,
            StopAllButton
        ];
        foreach (Button b in candidates)
        {
            if (b.Visibility == Visibility.Visible && b.IsEnabled)
                list.Add(b);
        }
        if (HeadphoneBanner.Visibility == Visibility.Visible && DismissHeadphoneButton.IsEnabled)
            list.Add(DismissHeadphoneButton);
        return list;
    }

    private List<UIElement> GetEnabledFooterTabControls()
    {
        var list = new List<UIElement>();
        if (EarOverlapBanner.Visibility == Visibility.Visible)
        {
            if (OpenVolumeMixerButton.IsEnabled)
                list.Add(OpenVolumeMixerButton);
            if (DismissEarOverlapButton.IsEnabled)
                list.Add(DismissEarOverlapButton);
        }
        if (RetryPowerRegisterButton.Visibility == Visibility.Visible && RetryPowerRegisterButton.IsEnabled)
            list.Add(RetryPowerRegisterButton);
        if (UndoButton.Visibility == Visibility.Visible && UndoButton.IsEnabled)
            list.Add(UndoButton);
        return list;
    }

    internal bool HandleMappedTableShortcut(string keyName, bool shift, bool ctrl)
    {
        AppSnapshot before = controller.GetSnapshot();
        bool handled = controller.HandleTableShortcut(keyName, shift, ctrl);
        if (!handled)
            return false;

        AppSnapshot after = controller.GetSnapshot();
        ApplySnapshot(after);
        SyncWpfKeyboardFocusToSnapshot();

        if (keyName is "+" or "-" or "0" &&
            before.Focus.Area == FocusArea.Cell &&
            after.Cells.TryGetValue((before.Focus.PrimaryId, before.Focus.SecondaryId), out CellSnapshot? afterCell))
        {
            string msg = afterCell.Locked
                ? $"ロック中のため音量は変わりません（{afterCell.VolumePercent}%）"
                : $"音量 {afterCell.VolumePercent}%";
            RaiseLiveAnnouncement(msg, assertive: false);
        }

        return true;
    }

    private static bool IsDescendantOf(DependencyObject child, DependencyObject ancestor)
    {
        DependencyObject? cur = child;
        while (cur is not null)
        {
            if (ReferenceEquals(cur, ancestor))
                return true;
            cur = VisualTreeHelper.GetParent(cur) ?? LogicalTreeHelper.GetParent(cur);
        }
        return false;
    }

    internal UIElement? ResolveFocusElementForSnapshot(AppSnapshot snap) => snap.Focus.Area switch
    {
        FocusArea.AddSourceButton => AddSourceButton,
        FocusArea.AddDestinationButton => AddDestinationButton,
        FocusArea.SourceHeader when sourceHeaders.TryGetValue(snap.Focus.PrimaryId, out SourceHeaderControl? sh) => sh,
        FocusArea.DestinationHeader when destHeaders.TryGetValue(snap.Focus.PrimaryId, out DestinationHeaderControl? dh) => dh,
        FocusArea.Cell when cellControls.TryGetValue((snap.Focus.PrimaryId, snap.Focus.SecondaryId), out TableCellControl? c) => c,
        FocusArea.OverlayRefreshButton => OverlayRefreshButton,
        FocusArea.OverlayCloseButton => OverlayCloseButton,
        FocusArea.OverlayAutoReduceToggle => overlayAutoReduceButton,
        FocusArea.OverlayThemeGroup => overlayThemeButtons.TryGetValue(currentThemePreference, out RadioButton? themeRb)
            ? themeRb
            : overlayThemeButtons.Values.FirstOrDefault(),
        FocusArea.OverlayCandidate when snap.Focus.CandidateKey is not null &&
            overlayCandidateButtons.TryGetValue(snap.Focus.CandidateKey, out Button? candBtn) => candBtn,
        FocusArea.StopSendingButton => StopSendButton,
        FocusArea.StopAllButton => StopAllButton,
        FocusArea.ReturnToStoppedButton => ErrorReturnToStoppedButton,
        _ => null
    };

    private void SyncWpfKeyboardFocusToSnapshot()
    {
        AppSnapshot snap = controller.GetSnapshot();
        IInputElement? currentFocused = Keyboard.FocusedElement
            ?? (AllowFocusSyncForTests ? FocusManager.GetFocusedElement(this) : null);
        if (snap.Focus.Area == FocusArea.OverlayThemeGroup &&
            currentFocused is RadioButton focusedThemeButton &&
            focusedThemeButton is { Visibility: Visibility.Visible, IsEnabled: true, Focusable: true } &&
            overlayThemeButtons.ContainsValue(focusedThemeButton))
        {
            return;
        }

        if (snap.Overlay.IsOpen &&
            overlayOpenVolumeMixerButton is { Visibility: Visibility.Visible, IsEnabled: true, Focusable: true } &&
            ReferenceEquals(currentFocused, overlayOpenVolumeMixerButton))
        {
            return;
        }

        if (snap.Overlay.IsOpen && currentFocused is Button { IsEnabled: true } focusedButton &&
            (ReferenceEquals(focusedButton, overlayPickRecordingFolderButton) ||
                ReferenceEquals(focusedButton, overlayClearRecordingFolderButton)))
        {
            return;
        }

        UIElement? target = ResolveFocusElementForSnapshot(snap);
        if (target is { Visibility: Visibility.Visible, IsEnabled: true, Focusable: true } &&
            !ReferenceEquals(Keyboard.FocusedElement, target))
        {
            target.Focus();
            if (target is FrameworkElement fe)
                fe.BringIntoView();
        }
    }

    // Internal test accessors
    internal SourceHeaderControl? GetSourceHeaderForTests(int sourceId) => sourceHeaders.GetValueOrDefault(sourceId);
    internal DestinationHeaderControl? GetDestHeaderForTests(int destId) => destHeaders.GetValueOrDefault(destId);
    internal TableCellControl? GetCellForTests(int sourceId, int destId) => cellControls.GetValueOrDefault((sourceId, destId));

    private sealed class InMemoryAppSettingsStore : IAppSettingsStore
    {
        private AppSettingsData current = AppSettingsData.Default;
        public AppSettingsData Load() => current;
        public void Save(AppSettingsData settings) => current = settings;
    }
}
