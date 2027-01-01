using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HwSoundMix.App.Core;
using HwSoundMix.App.Theme;
using HwSoundMix.Capture;

namespace HwSoundMix.App.Controls;

internal sealed class TableCellControl : Border
{
    private readonly Button lockButton;
    private readonly VolumeBarControl volumeBar;
    private readonly TextBlock percentText;
    private readonly Button muteButton;
    private readonly Button listenButton;
    private readonly TextBlock subLabelText;
    private readonly Border monitorEdge;
    private readonly Border focusRing;
    private readonly Border innerFocusRing;

    private CellSnapshot? lastCell;
    private string lastSourceName = string.Empty;
    private bool lastMonitor;
    private bool lastWarning;
    private string lastDestName = string.Empty;
    private string? lastUnavailableText;
    private bool lastIsFocusedCell;

    public int SourceId { get; }
    public int DestinationId { get; }

    public event Action<int, int>? CellFocused;
    public event Action<int, int>? LockToggled;
    public event Action<int, int, int>? VolumeChanged;
    public event Action<int, int>? MuteToggled;
    public event Action<int, int>? ListenToggled;

    internal Button LockButton => lockButton;
    internal VolumeBarControl VolumeBar => volumeBar;
    internal Button MuteButton => muteButton;
    internal Button ListenButton => listenButton;
    internal Border OuterRingForTests => focusRing;
    internal Border InnerFocusRingForTests => innerFocusRing;

    public TableCellControl(int sourceId, int destinationId)
    {
        SourceId = sourceId;
        DestinationId = destinationId;

        Focusable = true;
        KeyboardNavigation.SetIsTabStop(this, false); // Table is 1 Tab stop managed by MainWindow (m3-ui.md).
        FocusVisualStyle = null;
        VerticalAlignment = VerticalAlignment.Stretch;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.None);
        KeyboardNavigation.SetDirectionalNavigation(this, KeyboardNavigationMode.None);
        InputMethod.SetIsInputMethodEnabled(this, false);

        SetResourceReference(BackgroundProperty, "PaperBrush");
        SetResourceReference(BorderBrushProperty, "EdgeBrush");
        BorderThickness = new Thickness(0, 0, 1, 1);
        SetResourceReference(MinHeightProperty, "RowMinHeight");

        focusRing = new Border
        {
            Padding = new Thickness(2),
            BorderThickness = new Thickness(2),
            BorderBrush = Brushes.Transparent,
            SnapsToDevicePixels = true
        };

        innerFocusRing = new Border
        {
            Padding = new Thickness(10, 5, 10, 5),
            BorderThickness = new Thickness(2),
            BorderBrush = Brushes.Transparent,
            CornerRadius = new CornerRadius(3),
            SnapsToDevicePixels = true
        };

        var root = new Grid { VerticalAlignment = VerticalAlignment.Center };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(8) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Top line: [Lock] [VolumeBar] [100%]
        var topLine = new Grid();
        topLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topLine.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        topLine.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topLine.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        topLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        lockButton = CreateCellButton(42, Icons.LockOpen, null);
        lockButton.Click += (_, _) =>
        {
            FocusSelf();
            LockToggled?.Invoke(SourceId, DestinationId);
        };
        Grid.SetColumn(lockButton, 0);
        topLine.Children.Add(lockButton);

        volumeBar = new VolumeBarControl();
        volumeBar.VolumeChanged += pct =>
        {
            FocusSelf();
            VolumeChanged?.Invoke(SourceId, DestinationId, pct);
        };
        volumeBar.PreviewMouseLeftButtonDown += (_, _) => FocusSelf();
        Grid.SetColumn(volumeBar, 2);
        topLine.Children.Add(volumeBar);

        percentText = new TextBlock
        {
            Text = "100%",
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = FontWeights.SemiBold
        };
        percentText.SetResourceReference(TextBlock.FontSizeProperty, "FontValue");
        percentText.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");
        Grid.SetColumn(percentText, 4);
        topLine.Children.Add(percentText);

        Grid.SetRow(topLine, 0);
        root.Children.Add(topLine);

        // Bottom line: [Mute] [Listen] ... [SubLabel]
        var bottomLine = new Grid();
        bottomLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bottomLine.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var buttonsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        muteButton = CreateCellButton(42, Icons.SpeakerOn, null);
        muteButton.Click += (_, _) =>
        {
            FocusSelf();
            MuteToggled?.Invoke(SourceId, DestinationId);
        };
        buttonsPanel.Children.Add(muteButton);

        listenButton = CreateCellButton(42, Icons.Headphones, null);
        listenButton.Margin = new Thickness(8, 0, 0, 0);
        listenButton.Click += (_, _) =>
        {
            FocusSelf();
            ListenToggled?.Invoke(SourceId, DestinationId);
        };
        buttonsPanel.Children.Add(listenButton);

        Grid.SetColumn(buttonsPanel, 0);
        bottomLine.Children.Add(buttonsPanel);

        subLabelText = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(6, 0, 0, 0),
            Visibility = Visibility.Collapsed
        };
        subLabelText.SetResourceReference(TextBlock.FontSizeProperty, "FontSmall");
        subLabelText.SetResourceReference(TextBlock.ForegroundProperty, "SubBrush");
        Grid.SetColumn(subLabelText, 1);
        bottomLine.Children.Add(subLabelText);

        Grid.SetRow(bottomLine, 2);
        root.Children.Add(bottomLine);

        innerFocusRing.Child = root;
        focusRing.Child = innerFocusRing;
        monitorEdge = InstallMonitorEdge(this, focusRing);

        MouseLeftButtonDown += (_, _) => FocusSelf();
        GotKeyboardFocus += (_, _) => CellFocused?.Invoke(SourceId, DestinationId);
    }

    private void FocusSelf()
    {
        Focus();
        CellFocused?.Invoke(SourceId, DestinationId);
    }

    internal static Border InstallMonitorEdge(Border owner, Border content)
    {
        // Reserve the right strip inside the outer border so the bottom rule stays neutral.
        var edge = new Border
        {
            Width = 3,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        edge.SetResourceReference(BackgroundProperty, "MonitorEdgeBrush");
        DockPanel.SetDock(edge, Dock.Right);
        owner.Child = new DockPanel { Children = { edge, content } };
        return edge;
    }

    public void Update(
        CellSnapshot cell,
        string sourceName,
        string destName,
        SourceSnapshot source,
        DestinationSnapshot dest,
        bool isFocusedCell)
    {
        string? unavailable = BuildUnavailableShortText(source, dest);
        bool monitor = dest.Kind == DestinationKind.Ear;
        bool warning = dest.NeedsReselect && !DestinationHeaderControl.IsUnselectedMonitor(dest);
        bool cellChanged = lastCell != cell ||
            lastMonitor != monitor || lastWarning != warning ||
            lastSourceName != sourceName ||
            lastDestName != destName ||
            lastUnavailableText != unavailable ||
            lastIsFocusedCell != isFocusedCell;

        if (!cellChanged)
            return;

        bool prevLocked = lastCell?.Locked ?? !cell.Locked;
        bool prevCellMuted = lastCell?.CellMuted ?? !cell.CellMuted;
        bool prevListening = lastCell?.IsListening ?? !cell.IsListening;
        bool prevCanListen = lastCell?.CanListen ?? !cell.CanListen;
        string? prevListenReason = lastCell?.ListenDisabledReason;

        if (lastCell is null || lastMonitor != monitor)
        {
            BorderThickness = new Thickness(0, 0, monitor ? 0 : 1, 1);
            monitorEdge.Visibility = monitor ? Visibility.Visible : Visibility.Collapsed;
        }
        lastMonitor = monitor;
        lastWarning = warning;
        lastCell = cell;
        lastSourceName = sourceName;
        lastDestName = destName;
        lastUnavailableText = unavailable;
        lastIsFocusedCell = isFocusedCell;

        bool isDim = cell.EffectivelyMuted || unavailable is not null;

        // Cell background & focus border (inner ring distinguishes focused state while listening)
        if (cell.IsListening)
        {
            SetResourceReference(BackgroundProperty, "LavBrush");
            focusRing.SetResourceReference(BorderBrushProperty, "EarBrush");
            if (isFocusedCell)
                innerFocusRing.SetResourceReference(BorderBrushProperty, "ListenFocusInnerBrush");
            else
                innerFocusRing.BorderBrush = Brushes.Transparent;
        }
        else
        {
            string background = warning ? "GoldBrush"
                : isDim ? (monitor ? "MonitorOffBrush" : "OffBrush")
                : monitor ? "MonitorCellBrush" : "PaperBrush";
            SetResourceReference(BackgroundProperty, background);
            innerFocusRing.BorderBrush = Brushes.Transparent;
            if (isFocusedCell)
                focusRing.SetResourceReference(BorderBrushProperty, "OnBrush");
            else
                focusRing.BorderBrush = Brushes.Transparent;
        }

        // Volume & percent
        volumeBar.VolumePercent = cell.VolumePercent;
        volumeBar.IsLocked = cell.Locked;
        volumeBar.IsDimmed = isDim;

        percentText.Text = $"{cell.VolumePercent}%";
        percentText.SetResourceReference(TextBlock.ForegroundProperty, isDim ? "QuietBrush" : "InkBrush");

        // Lock button
        if (prevLocked != cell.Locked)
        {
            UpdateButtonVisual(
                lockButton,
                cell.Locked ? Icons.LockClosed : Icons.LockOpen,
                null,
                cell.Locked ? "GoldBrush" : "PaperBrush",
                cell.Locked ? "WarnBrush" : "SubBrush",
                cell.Locked ? "WarnBrush" : "EdgeBrush");
            lockButton.ToolTip = cell.Locked ? "音量のロックを解除（K）" : "音量をロック（K）";
            AutomationProperties.SetName(lockButton, cell.Locked ? $"{sourceName}から{destName}の音量をロック中" : $"{sourceName}から{destName}の音量をロック");
        }

        // Mute button (left-aligned with Lock; expands with text when cell itself is muted)
        if (prevCellMuted != cell.CellMuted)
        {
            UpdateButtonVisual(
                muteButton,
                cell.CellMuted ? Icons.SpeakerMuted : Icons.SpeakerOn,
                cell.CellMuted ? "ミュート" : null,
                cell.CellMuted ? "PinkBrush" : "PaperBrush",
                cell.CellMuted ? "MuteBrush" : "SubBrush",
                cell.CellMuted ? "MuteBrush" : "EdgeBrush");
            muteButton.ToolTip = cell.CellMuted ? "ミュートを解除（M / Space）" : "ミュート（M / Space）";
            AutomationProperties.SetName(muteButton, cell.CellMuted ? $"{sourceName}から{destName}はミュート中" : $"{sourceName}から{destName}をミュート");
        }

        // Listen button
        if (prevListening != cell.IsListening || prevCanListen != cell.CanListen || prevListenReason != cell.ListenDisabledReason)
        {
            listenButton.IsEnabled = cell.CanListen || cell.IsListening;
            UpdateButtonVisual(
                listenButton,
                Icons.Headphones,
                cell.IsListening ? "リスニング中" : null,
                cell.IsListening ? "ListenActiveBgBrush" : "PaperBrush",
                cell.IsListening ? "ListenActiveFgBrush" : "SubBrush",
                cell.IsListening ? "ListenActiveBgBrush" : "EdgeBrush");
            listenButton.ToolTip = cell.CanListen || cell.IsListening
                ? "ミュート中でも、自分だけに聞こえます（L）"
                : cell.ListenDisabledReason ?? "リスニングできません";
            AutomationProperties.SetName(listenButton, cell.IsListening
                ? $"{sourceName}を{destName}の音量でリスニング中"
                : $"{sourceName}を{destName}の音量で聴く");
        }

        // Sub-label: Unavailable / Self-loopback warning / External mute reason
        if (unavailable is not null)
        {
            subLabelText.Text = unavailable;
            subLabelText.SetResourceReference(TextBlock.ForegroundProperty, "SubBrush");
            subLabelText.ToolTip = null;
            subLabelText.Visibility = Visibility.Visible;
        }
        else if (cell.HasSelfLoopbackWarning)
        {
            subLabelText.Text = "⚠ 自己返送";
            subLabelText.SetResourceReference(TextBlock.ForegroundProperty, "WarnBrush");
            subLabelText.ToolTip = "相手の声が本人へ戻ります";
            subLabelText.Visibility = Visibility.Visible;
        }
        else if (!string.IsNullOrEmpty(cell.ExternalMuteReason))
        {
            subLabelText.Text = cell.ExternalMuteReason;
            subLabelText.SetResourceReference(TextBlock.ForegroundProperty, "SubBrush");
            subLabelText.ToolTip = null;
            subLabelText.Visibility = Visibility.Visible;
        }
        else
        {
            subLabelText.Text = string.Empty;
            subLabelText.Visibility = Visibility.Collapsed;
        }

        // Accessible name on the cell unit (m3-ui.md: row, column, volume, lock, cell mute, external mute reason, loss)
        string accessibleName = BuildAccessibleName(cell, sourceName, destName, unavailable);
        AutomationProperties.SetName(this, accessibleName);
        AutomationProperties.SetName(volumeBar, $"{sourceName}から{destName}の音量");
    }

    public static string BuildAccessibleName(CellSnapshot cell, string sourceName, string destName, string? unavailable)
    {
        var parts = new List<string>
        {
            $"{sourceName}を{destName}",
            $"{cell.VolumePercent}%"
        };

        if (cell.Locked)
            parts.Add("ロック中");
        if (cell.CellMuted)
            parts.Add("ミュート");
        if (!string.IsNullOrEmpty(cell.ExternalMuteReason))
            parts.Add(cell.ExternalMuteReason);
        if (cell.IsListening)
            parts.Add("リスニング中");
        if (cell.HasSelfLoopbackWarning)
            parts.Add("注意：相手の声が本人へ戻ります");
        if (!string.IsNullOrEmpty(unavailable))
            parts.Add(unavailable);

        return string.Join("、", parts);
    }

    private static string? BuildUnavailableShortText(SourceSnapshot source, DestinationSnapshot dest)
    {
        if (!source.Target.IsAssigned)
            return "未選択";
        if (source.RuntimeState == CaptureState.Lost)
            return source.Kind == SourceKind.App ? "終了" : "機器なし";
        if (source.RuntimeState == CaptureState.Failed)
            return "取得不可";

        if (!dest.Target.IsAssigned)
            return "未選択";
        if (dest.RuntimeState == CaptureState.Lost)
            return dest.ReceiverEnded ? "録音終了" : "機器なし";
        if (dest.RuntimeState == CaptureState.Failed)
            return "出力不可";

        return null;
    }

    private static Button CreateCellButton(double minWidth, Geometry iconData, string? label)
    {
        var btn = new Button
        {
            MinWidth = minWidth,
            Padding = new Thickness(9, 0, 9, 0),
            Focusable = false,
            Cursor = Cursors.Hand
        };
        btn.SetResourceReference(FrameworkElement.StyleProperty, "MixButtonStyle");
        UpdateButtonVisual(btn, iconData, label, "PaperBrush", "SubBrush", "EdgeBrush");
        return btn;
    }

    internal static void UpdateButtonVisual(
        Button button,
        Geometry iconData,
        string? label,
        string bgKey,
        string fgKey,
        string borderKey)
    {
        button.SetResourceReference(Control.BackgroundProperty, bgKey);
        button.SetResourceReference(Control.ForegroundProperty, fgKey);
        button.SetResourceReference(Control.BorderBrushProperty, borderKey);

        var sp = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        sp.Children.Add(Icons.Create(iconData, "IconSizeSmall"));
        if (!string.IsNullOrEmpty(label))
        {
            sp.Children.Add(new TextBlock
            {
                Text = label,
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                FontWeight = FontWeights.SemiBold
            });
        }
        button.Content = sp;
    }

    protected override AutomationPeer OnCreateAutomationPeer() =>
        new TableCellAutomationPeer(this);

    private sealed class TableCellAutomationPeer(TableCellControl owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.DataItem;
        protected override string GetClassNameCore() => nameof(TableCellControl);
    }
}
