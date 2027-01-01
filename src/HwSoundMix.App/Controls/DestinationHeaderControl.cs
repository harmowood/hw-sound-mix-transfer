using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HwSoundMix.App.Core;
using HwSoundMix.App.Input;
using HwSoundMix.App.Theme;
using HwSoundMix.Capture;

namespace HwSoundMix.App.Controls;

internal sealed class DestinationHeaderControl : Border
{
    private readonly Border focusRing;
    private readonly Border innerFocusRing;
    private readonly ContentPresenter iconHost;
    private readonly TextBlock nameText;
    private readonly TextBox renameBox;
    private readonly Border tagBadge;
    private readonly TextBlock tagText;
    private readonly TextBlock description = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock statusText;
    private readonly SegmentedMeter meter;
    private readonly TextBlock dbText;
    private readonly Button muteButton;
    private readonly Button listenButton;
    private readonly Button reselectButton;
    private readonly Button moreButton;

    private DestinationSnapshot? lastSnap;
    private bool lastIsListening;
    private bool lastIsFocused;
    private bool isRenaming;
    private string? focusedDbSnapshot;
    private IReadOnlyList<SourceSnapshot> latestSources = [];

    public int DestinationId { get; }
    public bool IsRenaming => isRenaming;

    public event Action<int>? HeaderFocused;
    public event Action<int>? MuteToggled;
    public event Action<int>? ListenToggled;
    public event Action<int>? ReselectRequested;
    public event Action<int>? RewaitRequested;
    public event Action<int>? RemoveRequested;
    public event Action<int>? ClearMonitorRequested;

    internal static bool IsUnselectedMonitor(DestinationSnapshot snap) =>
        snap.Kind == DestinationKind.Ear && !snap.Target.IsAssigned && string.IsNullOrEmpty(snap.Target.SavedDeviceId);
    public event Action<int, string>? RenameCommitted;
    public event Action<int, int?>? TargetAppSelected;
    public event Action? StopAllRequested;

    internal Button MuteButton => muteButton;
    internal Button ListenButton => listenButton;
    internal Button ReselectButton => reselectButton;
    internal Button MoreButton => moreButton;
    internal TextBox RenameTextBox => renameBox;
    internal TextBlock StatusTextForTests => statusText;
    internal Border OuterRingForTests => focusRing;
    internal Border InnerFocusRingForTests => innerFocusRing;

    public DestinationHeaderControl(int destId, DestinationKind kind)
    {
        DestinationId = destId;

        Focusable = true;
        KeyboardNavigation.SetIsTabStop(this, false); // Table is 1 Tab stop managed by MainWindow (m3-ui.md).
        FocusVisualStyle = null;
        VerticalAlignment = VerticalAlignment.Stretch;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.None);
        KeyboardNavigation.SetDirectionalNavigation(this, KeyboardNavigationMode.None);
        InputMethod.SetIsInputMethodEnabled(this, false);

        SetResourceReference(BackgroundProperty, "HeadBrush");
        bool monitor = kind == DestinationKind.Ear;
        SetResourceReference(BorderBrushProperty, "EdgeBrush");
        BorderThickness = new Thickness(0, 0, monitor ? 0 : 1, 1);
        SetResourceReference(MinHeightProperty, "DestHeaderMinHeight");

        focusRing = new Border
        {
            Padding = new Thickness(2),
            BorderThickness = new Thickness(2),
            BorderBrush = Brushes.Transparent,
            SnapsToDevicePixels = true
        };

        innerFocusRing = new Border
        {
            Padding = new Thickness(10, 2, 10, 2),
            BorderThickness = new Thickness(2),
            BorderBrush = Brushes.Transparent,
            CornerRadius = new CornerRadius(3),
            SnapsToDevicePixels = true
        };

        var root = new Grid { VerticalAlignment = VerticalAlignment.Center };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(4) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(4) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Row 0: Icon + Name + Tag (自動調整中 / 音割れ / 状態)
        var nameRow = new Grid();
        nameRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        nameRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        nameRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        nameRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        iconHost = new ContentPresenter
        {
            VerticalAlignment = VerticalAlignment.Center,
            Content = Icons.CreateResourceBound(
                kind == DestinationKind.Ear ? Icons.Headphones : Icons.VirtualMicArrow,
                "SubBrush",
                "IconSizeMedium")
        };
        Grid.SetColumn(iconHost, 0);
        nameRow.Children.Add(iconHost);

        nameText = new TextBlock
        {
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        nameText.SetResourceReference(TextBlock.FontSizeProperty, "FontHeading");
        nameText.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");
        Grid.SetColumn(nameText, 2);
        nameRow.Children.Add(nameText);

        renameBox = new TextBox
        {
            Visibility = Visibility.Collapsed,
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(4, 1, 4, 1)
        };
        InputMethod.SetIsInputMethodEnabled(renameBox, true);
        renameBox.SetResourceReference(Control.FontSizeProperty, "FontBody");
        renameBox.SetResourceReference(Control.BackgroundProperty, "PaperBrush");
        renameBox.SetResourceReference(Control.ForegroundProperty, "InkBrush");
        renameBox.SetResourceReference(Control.BorderBrushProperty, "OnBrush");
        renameBox.PreviewKeyDown += OnRenameKeyDown;
        renameBox.LostKeyboardFocus += (_, _) => CommitRename();
        Grid.SetColumn(renameBox, 2);
        nameRow.Children.Add(renameBox);

        var rightPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0)
        };

        tagText = new TextBlock
        {
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        tagText.SetResourceReference(TextBlock.FontSizeProperty, "FontSmall");

        tagBadge = new Border
        {
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 1, 6, 1),
            Visibility = Visibility.Collapsed,
            Child = tagText
        };
        rightPanel.Children.Add(tagBadge);

        Grid.SetColumn(rightPanel, 3);
        nameRow.Children.Add(rightPanel);

        Grid.SetRow(nameRow, 0);
        root.Children.Add(nameRow);

        // Row 1: Wait / loss / unassigned status text (auto-collapsed when empty, wraps cleanly when long)
        statusText = new TextBlock
        {
            Visibility = Visibility.Collapsed,
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0)
        };
        statusText.SetResourceReference(TextBlock.FontSizeProperty, "FontSmall");
        statusText.SetResourceReference(TextBlock.ForegroundProperty, "WarnBrush");
        description.SetResourceReference(TextBlock.FontSizeProperty, "FontSmall");
        description.SetResourceReference(TextBlock.ForegroundProperty, "SubBrush");
        var details = new StackPanel();
        details.Children.Add(description);
        details.Children.Add(statusText);
        Grid.SetRow(details, 1);
        root.Children.Add(details);

        // Row 3: Meter + dB
        var meterRow = new Grid();
        meterRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        meterRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        meterRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        meter = new SegmentedMeter { VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(meter, 0);
        meterRow.Children.Add(meter);

        dbText = new TextBlock
        {
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = FontWeights.SemiBold
        };
        dbText.SetResourceReference(TextBlock.FontSizeProperty, "FontDb");
        dbText.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");
        Grid.SetColumn(dbText, 2);
        meterRow.Children.Add(dbText);

        Grid.SetRow(meterRow, 3);
        root.Children.Add(meterRow);

        // Row 5: [Mute] [Listen (VirtualMic only)] [選び直す?] ... […]
        var btnRow = new Grid();
        btnRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        btnRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
        btnRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 列ミュートの文字が増えても、右端のメニューを残してボタン単位で折り返す。
        var leftBtns = new WrapPanel
        {
            Margin = new Thickness(-4, -2, -4, -2),
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        muteButton = new Button
        {
            Margin = new Thickness(4, 2, 4, 2),
            MinWidth = 42,
            Padding = new Thickness(9, 0, 9, 0),
            Focusable = false,
            Cursor = Cursors.Hand
        };
        muteButton.SetResourceReference(StyleProperty, "MixButtonStyle");
        TableCellControl.UpdateButtonVisual(muteButton, Icons.SpeakerOn, null, "PaperBrush", "SubBrush", "EdgeBrush");
        muteButton.Click += (_, _) =>
        {
            FocusSelf();
            MuteToggled?.Invoke(DestinationId);
        };
        leftBtns.Children.Add(muteButton);

        listenButton = new Button
        {
            MinWidth = 42,
            Margin = new Thickness(4, 2, 4, 2),
            Padding = new Thickness(9, 0, 9, 0),
            Visibility = kind == DestinationKind.Ear ? Visibility.Collapsed : Visibility.Visible,
            Focusable = false,
            Cursor = Cursors.Hand
        };
        listenButton.SetResourceReference(StyleProperty, "MixButtonStyle");
        TableCellControl.UpdateButtonVisual(listenButton, Icons.Headphones, null, "PaperBrush", "SubBrush", "EdgeBrush");
        listenButton.Click += (_, _) =>
        {
            FocusSelf();
            ListenToggled?.Invoke(DestinationId);
        };
        leftBtns.Children.Add(listenButton);

        reselectButton = new Button
        {
            Content = "選び直す",
            Margin = new Thickness(4, 2, 4, 2),
            Padding = new Thickness(8, 0, 8, 0),
            Visibility = Visibility.Collapsed,
            Focusable = false,
            Cursor = Cursors.Hand
        };
        reselectButton.SetResourceReference(StyleProperty, "MixButtonStyle");
        ToolTipService.SetShowOnDisabled(reselectButton, true);
        reselectButton.SetResourceReference(Control.ForegroundProperty, "InkBrush");
        reselectButton.Click += (_, _) =>
        {
            FocusSelf();
            if (lastSnap?.ReceiverEnded == true)
                RewaitRequested?.Invoke(DestinationId);
            else
                ReselectRequested?.Invoke(DestinationId);
        };
        leftBtns.Children.Add(reselectButton);

        Grid.SetColumn(leftBtns, 0);
        btnRow.Children.Add(leftBtns);

        moreButton = new Button
        {
            VerticalAlignment = VerticalAlignment.Top,
            MinWidth = 36,
            Padding = new Thickness(8, 0, 8, 0),
            Focusable = false,
            Cursor = Cursors.Hand,
            ToolTip = "メニュー（Enter）"
        };
        moreButton.SetResourceReference(StyleProperty, "MixButtonStyle");
        TableCellControl.UpdateButtonVisual(moreButton, Icons.MoreDots, null, "PaperBrush", "SubBrush", "EdgeBrush");
        moreButton.Click += (_, _) =>
        {
            FocusSelf();
            OpenMenu();
        };
        Grid.SetColumn(moreButton, 2);
        btnRow.Children.Add(moreButton);

        Grid.SetRow(btnRow, 5);
        root.Children.Add(btnRow);

        innerFocusRing.Child = root;
        focusRing.Child = innerFocusRing;
        if (monitor)
            TableCellControl.InstallMonitorEdge(this, focusRing).Visibility = Visibility.Visible;
        else
            Child = focusRing;

        MouseLeftButtonDown += (_, _) => FocusSelf();
        GotKeyboardFocus += (_, _) =>
        {
            focusedDbSnapshot = lastSnap?.Meter.DisplayDb;
            if (lastSnap is not null)
                AutomationProperties.SetName(this, BuildAccessibleName(lastSnap, lastIsListening, focusedDbSnapshot));
            HeaderFocused?.Invoke(DestinationId);
        };
        LostKeyboardFocus += (_, _) => focusedDbSnapshot = null;
    }

    private void FocusSelf()
    {
        if (!isRenaming)
            Focus();
        HeaderFocused?.Invoke(DestinationId);
    }

    public void BeginRename()
    {
        if (lastSnap is null || isRenaming)
            return;

        isRenaming = true;
        nameText.Visibility = Visibility.Collapsed;
        renameBox.Text = lastSnap.Name;
        renameBox.Visibility = Visibility.Visible;
        renameBox.Focus();
        renameBox.SelectAll();
    }

    public void OpenMenu()
    {
        ContextMenu? menu = BuildMenu();
        if (menu is null)
            return;

        menu.PlacementTarget = moreButton;
        menu.IsOpen = true;
    }

    internal ContextMenu? BuildMenu()
    {
        if (lastSnap is null)
            return null;

        var menu = new ContextMenu();
        if (Application.Current is null && Window.GetWindow(this) is Window ownerWin)
            menu.Resources.MergedDictionaries.Add(ownerWin.Resources);
        menu.PreviewKeyDown += (_, e) =>
        {
            if (SourceHeaderControl.TryHandleMenuEmergencyStop(menu, e.Key,
                (Keyboard.Modifiers & ModifierKeys.Control) != 0,
                (Keyboard.Modifiers & ModifierKeys.Shift) != 0,
                StopAllRequested,
                e.ImeProcessedKey))
            {
                e.Handled = true;
            }
        };

        var reselectItem = new MenuItem { Header = IsUnselectedMonitor(lastSnap) ? "機器を選ぶ" : "選び直す" };
        reselectItem.Click += (_, _) => ReselectRequested?.Invoke(DestinationId);
        if (lastSnap.ReceiverEnded)
        {
            var rewaitItem = new MenuItem { Header = "再接続待ち", IsEnabled = lastSnap.CanRewait };
            rewaitItem.Click += (_, _) => RewaitRequested?.Invoke(DestinationId);
            menu.Items.Add(rewaitItem);
        }

        var renameItem = new MenuItem { Header = "名前の変更（F2）" };
        renameItem.Click += (_, _) => Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, BeginRename);

        if (lastSnap.NeedsReselect)
        {
            menu.Items.Add(reselectItem);
            menu.Items.Add(renameItem);
        }
        else
        {
            menu.Items.Add(renameItem);
            menu.Items.Add(reselectItem);
        }

        if (lastSnap.Kind == DestinationKind.VirtualMic)
        {
            var targetAppMenu = new MenuItem { Header = "相手のアプリを指定" };
            var noneItem = new MenuItem
            {
                Header = "指定しない",
                IsCheckable = true,
                IsChecked = lastSnap.TargetAppSourceId is null
            };
            noneItem.Click += (_, _) => TargetAppSelected?.Invoke(DestinationId, null);
            targetAppMenu.Items.Add(noneItem);

            var appSources = latestSources.Where(s => s.Kind == SourceKind.App).ToList();
            if (appSources.Count > 0)
            {
                targetAppMenu.Items.Add(new Separator());
                foreach (SourceSnapshot app in appSources)
                {
                    int appId = app.Id;
                    var item = new MenuItem
                    {
                        Header = app.Name,
                        IsCheckable = true,
                        IsChecked = lastSnap.TargetAppSourceId == appId
                    };
                    item.Click += (_, _) => TargetAppSelected?.Invoke(DestinationId, appId);
                    targetAppMenu.Items.Add(item);
                }
            }

            menu.Items.Add(targetAppMenu);
        }

        menu.Items.Add(new Separator());
        if (lastSnap.Kind == DestinationKind.Ear)
        {
            var clearItem = new MenuItem
            {
                Header = "機器の選択を解除（音を止める）",
                IsEnabled = !IsUnselectedMonitor(lastSnap)
            };
            clearItem.Click += (_, _) => ClearMonitorRequested?.Invoke(DestinationId);
            menu.Items.Add(clearItem);
        }
        else
        {
            var removeItem = new MenuItem { Header = "削除（Delete）" };
            removeItem.Click += (_, _) => RemoveRequested?.Invoke(DestinationId);
            menu.Items.Add(removeItem);
        }

        return menu;
    }

    private void OnRenameKeyDown(object sender, KeyEventArgs e)
    {
        if (TryHandleRenameKeyDown(e.Key, e.ImeProcessedKey,
            (Keyboard.Modifiers & ModifierKeys.Control) != 0,
            (Keyboard.Modifiers & ModifierKeys.Shift) != 0))
        {
            e.Handled = true;
        }
    }

    internal bool TryHandleRenameKeyDown(Key key, Key imeProcessedKey, bool ctrl, bool shift)
    {
        if (TableKeyboardRouter.IsEmergencyStopKey(key, imeProcessedKey, ctrl, shift))
        {
            StopAllRequested?.Invoke();
            return true;
        }

        if (key == Key.Enter)
        {
            CommitRename();
            Focus();
            return true;
        }

        if (key == Key.Escape)
        {
            CancelRename();
            Focus();
            return true;
        }

        return false;
    }

    private void CommitRename()
    {
        if (!isRenaming)
            return;

        string text = renameBox.Text.Trim();
        isRenaming = false;
        renameBox.Visibility = Visibility.Collapsed;
        nameText.Visibility = Visibility.Visible;

        if (!string.IsNullOrWhiteSpace(text) && lastSnap is not null && text != lastSnap.Name)
            RenameCommitted?.Invoke(DestinationId, text);
    }

    private void CancelRename()
    {
        if (!isRenaming)
            return;

        isRenaming = false;
        renameBox.Visibility = Visibility.Collapsed;
        nameText.Visibility = Visibility.Visible;
    }

    public void Update(
        DestinationSnapshot snap,
        bool isListeningDest,
        bool isFocused,
        IReadOnlyList<SourceSnapshot> allSources)
    {
        latestSources = allSources;

        bool structuralChanged = lastSnap is null ||
            lastSnap.Target != snap.Target ||
            lastSnap.Target.DeviceName != snap.Target.DeviceName ||
            lastSnap.Name != snap.Name ||
            lastSnap.ColumnMuted != snap.ColumnMuted ||
            lastSnap.RuntimeState != snap.RuntimeState ||
            lastSnap.WaitReason != snap.WaitReason ||
            lastSnap.StatusText != snap.StatusText ||
            lastSnap.NeedsReselect != snap.NeedsReselect ||
            lastSnap.ReceiverEnded != snap.ReceiverEnded ||
            lastSnap.CanRewait != snap.CanRewait ||
            lastSnap.CanListen != snap.CanListen ||
            lastSnap.ListenDisabledReason != snap.ListenDisabledReason ||
            lastSnap.TargetAppSourceId != snap.TargetAppSourceId ||
            lastIsListening != isListeningDest ||
            lastIsFocused != isFocused;

        bool meterChanged = lastSnap is null || lastSnap.Meter != snap.Meter;

        if (!structuralChanged && !meterChanged)
            return;

        bool prevMuted = lastSnap?.ColumnMuted ?? !snap.ColumnMuted;
        bool prevListening = lastIsListening;
        bool prevCanListen = lastSnap?.CanListen ?? !snap.CanListen;
        string? prevListenReason = lastSnap?.ListenDisabledReason;
        bool unselected = IsUnselectedMonitor(snap);
        bool warning = snap.NeedsReselect && !unselected;
        bool previousWarning = lastSnap is { NeedsReselect: true } && !IsUnselectedMonitor(lastSnap);

        lastSnap = snap;
        lastIsListening = isListeningDest;
        lastIsFocused = isFocused;

        if (structuralChanged)
        {
            if (previousWarning != warning || iconHost.Content is null)
            {
                iconHost.Content = Icons.CreateResourceBound(
                    snap.Kind == DestinationKind.Ear ? Icons.Headphones : Icons.VirtualMicArrow,
                    warning ? "WarnBrush" : "SubBrush",
                    "IconSizeMedium");
            }
            nameText.Text = snap.Name;
            description.Text = Describe(snap);
            description.Visibility = description.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            nameText.ToolTip = snap.Name;
            ToolTip = description.ToolTip = VirtualMicGuidance(snap);

            if (isListeningDest)
            {
                SetResourceReference(BackgroundProperty, "LavBrush");
                focusRing.SetResourceReference(BorderBrushProperty, "EarBrush");
                if (isFocused)
                    innerFocusRing.SetResourceReference(BorderBrushProperty, "ListenFocusInnerBrush");
                else
                    innerFocusRing.BorderBrush = Brushes.Transparent;
            }
            else if (warning)
            {
                SetResourceReference(BackgroundProperty, "GoldBrush");
                innerFocusRing.BorderBrush = Brushes.Transparent;
                if (isFocused)
                    focusRing.SetResourceReference(BorderBrushProperty, "OnBrush");
                else
                    focusRing.BorderBrush = Brushes.Transparent;
            }
            else
            {
                SetResourceReference(BackgroundProperty, snap.Kind == DestinationKind.Ear ? "MonitorHeadBrush" : "HeadBrush");
                innerFocusRing.BorderBrush = Brushes.Transparent;
                if (isFocused)
                    focusRing.SetResourceReference(BorderBrushProperty, "OnBrush");
                else
                    focusRing.BorderBrush = Brushes.Transparent;
            }

            nameText.SetResourceReference(TextBlock.ForegroundProperty, warning ? "WarnBrush" : "InkBrush");

            if (!string.IsNullOrEmpty(snap.StatusText))
            {
                statusText.Text = snap.StatusText;
                string statusBrush = unselected ? "SubBrush" : snap.RuntimeState == CaptureState.Starting
                    ? (snap.WaitReason == OutputWaitReason.WaitingForCapture ? "EarBrush" : "SubBrush")
                    : "WarnBrush";
                statusText.SetResourceReference(TextBlock.ForegroundProperty, statusBrush);
                statusText.Visibility = Visibility.Visible;
            }
            else
            {
                statusText.Text = string.Empty;
                statusText.Visibility = Visibility.Collapsed;
            }

            reselectButton.Content = snap.ReceiverEnded ? "再接続待ち" : unselected ? "機器を選ぶ" : "選び直す";
            reselectButton.ToolTip = snap.ReceiverEnded ? "受け手の次の録音を待ちます" : null;
            reselectButton.IsEnabled = !snap.ReceiverEnded || snap.CanRewait;
            reselectButton.Visibility = snap.NeedsReselect ? Visibility.Visible : Visibility.Collapsed;

            if (prevMuted != snap.ColumnMuted)
            {
                TableCellControl.UpdateButtonVisual(
                    muteButton,
                    snap.ColumnMuted ? Icons.SpeakerMuted : Icons.SpeakerOn,
                    snap.ColumnMuted ? "ミュート" : null,
                    snap.ColumnMuted ? "PinkBrush" : "PaperBrush",
                    snap.ColumnMuted ? "MuteBrush" : "SubBrush",
                    snap.ColumnMuted ? "MuteBrush" : "EdgeBrush");
                muteButton.ToolTip = snap.ColumnMuted ? "列のミュートを解除（M / Space）" : "この列をミュート（M / Space）";
                AutomationProperties.SetName(muteButton, snap.ColumnMuted ? $"{snap.Name}は列でミュート中" : $"{snap.Name}の列をミュート");
            }

            if (snap.Kind != DestinationKind.Ear &&
                (prevListening != isListeningDest || prevCanListen != snap.CanListen || prevListenReason != snap.ListenDisabledReason))
            {
                listenButton.IsEnabled = snap.CanListen || isListeningDest;
                TableCellControl.UpdateButtonVisual(
                    listenButton,
                    Icons.Headphones,
                    isListeningDest ? "リスニング中" : null,
                    isListeningDest ? "ListenActiveBgBrush" : "PaperBrush",
                    isListeningDest ? "ListenActiveFgBrush" : "SubBrush",
                    isListeningDest ? "ListenActiveBgBrush" : "EdgeBrush");
                listenButton.ToolTip = snap.CanListen || isListeningDest
                    ? "この送り先に届く音をまとめて聴く（L）"
                    : snap.ListenDisabledReason ?? "リスニングできません";
                AutomationProperties.SetName(listenButton, isListeningDest
                    ? $"{snap.Name}をリスニング中"
                    : $"{snap.Name}に届く音を聴く");
            }

            AutomationProperties.SetName(moreButton, $"{snap.Name}のメニュー");
            AutomationProperties.SetName(reselectButton, snap.ReceiverEnded
                ? $"{snap.Name}の再接続待ち"
                : unselected ? $"{snap.Name}の機器を選ぶ" : $"{snap.Name}を選び直す");
        }

        if (meterChanged || structuralChanged)
        {
            if (snap.Meter.IsClipping)
            {
                tagText.Text = "音割れ";
                tagText.SetResourceReference(TextBlock.ForegroundProperty, "MuteBrush");
                tagBadge.SetResourceReference(BackgroundProperty, "PinkBrush");
                tagBadge.SetResourceReference(BorderBrushProperty, "MuteBrush");
                tagBadge.Visibility = Visibility.Visible;
            }
            else if (snap.Meter.IsAutoReducing)
            {
                tagText.Text = "自動調整中";
                tagText.SetResourceReference(TextBlock.ForegroundProperty, "WarnBrush");
                tagBadge.SetResourceReference(BackgroundProperty, "GoldBrush");
                tagBadge.SetResourceReference(BorderBrushProperty, "WarnBrush");
                tagBadge.Visibility = Visibility.Visible;
            }
            else
            {
                tagBadge.Visibility = Visibility.Collapsed;
            }

            meter.IsActive = !snap.NeedsReselect && !string.IsNullOrEmpty(snap.Meter.DisplayDb);
            meter.BarDb = snap.Meter.BarDb;
            dbText.Text = snap.Meter.DisplayDb;
            dbText.Visibility = string.IsNullOrEmpty(snap.Meter.DisplayDb) ? Visibility.Hidden : Visibility.Visible;
            dbText.SetResourceReference(
                TextBlock.ForegroundProperty,
                snap.Meter.DisplayDb == "無音" ? "SubBrush" : "InkBrush");
            dbText.FontWeight = snap.Meter.DisplayDb == "無音" ? FontWeights.Normal : FontWeights.SemiBold;
        }

        // Update AutomationProperties.Name ONLY on structural changes (never on 0.5s meter ticks!).
        if (structuralChanged)
        {
            string? db = IsKeyboardFocused ? focusedDbSnapshot : snap.Meter.DisplayDb;
            AutomationProperties.SetName(this, BuildAccessibleName(snap, isListeningDest, db));
        }
    }

    internal ContentPresenter IconHostForTests => iconHost;

    private static string? VirtualMicGuidance(DestinationSnapshot snap)
    {
        if (snap.Kind != DestinationKind.VirtualMic)
            return null;
        if (snap.ReceiverEnded)
            return "［再接続待ち］で受け手の次の録音を待ちます。";
        if (snap.NeedsReselect || !snap.Target.IsAssigned)
            return "先に［選び直す］で仮想マイクを選んでください。";
        return string.IsNullOrWhiteSpace(snap.Target.DeviceName)
            ? "通話・配信アプリのマイク（入力）にこの仮想マイクを選んでください。"
            : $"通話・配信アプリのマイク（入力）に「{snap.Target.DeviceName}」を選んでください。";
    }

    private static string Describe(DestinationSnapshot snap)
    {
        if (snap.Kind == DestinationKind.VirtualMic)
            return "通話・配信アプリのマイクに選ぶ";
        if (!snap.Target.IsAssigned || snap.RuntimeState is CaptureState.Lost or CaptureState.Failed)
            return string.Empty;
        return string.IsNullOrEmpty(snap.Target.DeviceName) ? string.Empty : $"自分で聴く：{snap.Target.DeviceName}";
    }

    public static string BuildAccessibleName(DestinationSnapshot snap, bool isListening, string? dbOverride = null)
    {
        var parts = new List<string> { snap.Name };
        string kind = snap.Kind == DestinationKind.Ear ? "モニター出力" : "仮想マイク";
        if (!snap.Name.Contains(kind, StringComparison.Ordinal))
            parts.Add(kind);
        string detail = Describe(snap);
        if (detail.Length > 0)
            parts.Add(detail);
        if (snap.ColumnMuted)
            parts.Add("列でミュート中");
        if (isListening)
            parts.Add("リスニング中");
        if (snap.Meter.IsClipping)
            parts.Add("音割れ");
        else if (snap.Meter.IsAutoReducing)
            parts.Add("自動調整中");
        if (!string.IsNullOrEmpty(snap.StatusText))
            parts.Add(snap.StatusText);
        string? db = dbOverride ?? snap.Meter.DisplayDb;
        if (!string.IsNullOrEmpty(db))
            parts.Add(db);
        return string.Join("、", parts);
    }

    protected override AutomationPeer OnCreateAutomationPeer() =>
        new DestinationHeaderAutomationPeer(this);

    private sealed class DestinationHeaderAutomationPeer(DestinationHeaderControl owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.HeaderItem;
        protected override string GetClassNameCore() => nameof(DestinationHeaderControl);
        protected override string GetNameCore()
        {
            if (owner.lastSnap is not null)
            {
                string? db = owner.IsKeyboardFocused || owner.focusedDbSnapshot is not null
                    ? owner.focusedDbSnapshot
                    : owner.lastSnap.Meter.DisplayDb;
                return BuildAccessibleName(owner.lastSnap, owner.lastIsListening, db);
            }
            return base.GetNameCore();
        }
    }
}
