using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HwSoundMix.App.Core;
using HwSoundMix.App.Input;
using HwSoundMix.App.Theme;

namespace HwSoundMix.App.Controls;

internal sealed class SourceHeaderControl : Border
{
    private readonly Border focusRing;
    private readonly ContentPresenter iconHost;
    private readonly TextBlock nameText;
    private readonly TextBox renameBox;
    private readonly TextBlock statusText;
    private readonly TextBlock detailBadge;
    private readonly SegmentedMeter meter;
    private readonly TextBlock dbText;
    private readonly Button muteButton;
    private readonly Button reselectButton;
    private readonly Button moreButton;

    private SourceSnapshot? lastSnap;
    private bool lastIsFocused;
    private bool isRenaming;
    private string? focusedDbSnapshot;

    public int SourceId { get; }
    public bool IsRenaming => isRenaming;

    public event Action<int>? HeaderFocused;
    public event Action<int>? MuteToggled;
    public event Action<int>? ReselectRequested;
    public event Action<int>? RemoveRequested;
    public event Action<int, string>? RenameCommitted;
    public event Action? StopAllRequested;

    internal Button MuteButton => muteButton;
    internal Button ReselectButton => reselectButton;
    internal Button MoreButton => moreButton;
    internal TextBox RenameTextBox => renameBox;
    internal TextBlock DbTextForTests => dbText;
    internal TextBlock StatusTextForTests => statusText;

    public SourceHeaderControl(int sourceId)
    {
        SourceId = sourceId;

        Focusable = true;
        KeyboardNavigation.SetIsTabStop(this, false); // Table is 1 Tab stop managed by MainWindow (m3-ui.md).
        FocusVisualStyle = null;
        VerticalAlignment = VerticalAlignment.Stretch;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.None);
        KeyboardNavigation.SetDirectionalNavigation(this, KeyboardNavigationMode.None);
        InputMethod.SetIsInputMethodEnabled(this, false);

        SetResourceReference(BackgroundProperty, "HeadBrush");
        SetResourceReference(BorderBrushProperty, "EdgeBrush");
        BorderThickness = new Thickness(0, 0, 1, 1);
        SetResourceReference(MinHeightProperty, "RowMinHeight");

        focusRing = new Border
        {
            Padding = new Thickness(14, 7, 14, 7),
            BorderThickness = new Thickness(2),
            BorderBrush = Brushes.Transparent,
            SnapsToDevicePixels = true
        };

        var root = new Grid { VerticalAlignment = VerticalAlignment.Center };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(6) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(6) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Row 0: Icon + Name (or RenameBox) + Status/Warning
        var nameRow = new Grid();
        nameRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        nameRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        nameRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        nameRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        iconHost = new ContentPresenter { VerticalAlignment = VerticalAlignment.Center };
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

        var rightTags = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0)
        };

        detailBadge = new TextBlock
        {
            Visibility = Visibility.Collapsed,
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 6, 0)
        };
        detailBadge.SetResourceReference(TextBlock.FontSizeProperty, "FontSmall");
        detailBadge.SetResourceReference(TextBlock.ForegroundProperty, "WarnBrush");
        rightTags.Children.Add(detailBadge);

        statusText = new TextBlock
        {
            Visibility = Visibility.Collapsed,
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = FontWeights.SemiBold
        };
        statusText.SetResourceReference(TextBlock.FontSizeProperty, "FontSmall");
        statusText.SetResourceReference(TextBlock.ForegroundProperty, "WarnBrush");
        rightTags.Children.Add(statusText);

        Grid.SetColumn(rightTags, 3);
        nameRow.Children.Add(rightTags);

        Grid.SetRow(nameRow, 0);
        root.Children.Add(nameRow);

        // Row 2: Meter + dB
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

        Grid.SetRow(meterRow, 2);
        root.Children.Add(meterRow);

        // Row 4: [Mute] [選び直す?] ... […]
        var btnRow = new Grid();
        btnRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        btnRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        btnRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftBtns = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        muteButton = new Button
        {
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
            MuteToggled?.Invoke(SourceId);
        };
        leftBtns.Children.Add(muteButton);

        reselectButton = new Button
        {
            Content = "選び直す",
            Margin = new Thickness(8, 0, 0, 0),
            Padding = new Thickness(8, 0, 8, 0),
            Visibility = Visibility.Collapsed,
            Focusable = false,
            Cursor = Cursors.Hand
        };
        reselectButton.SetResourceReference(StyleProperty, "MixButtonStyle");
        reselectButton.SetResourceReference(Control.ForegroundProperty, "InkBrush");
        reselectButton.Click += (_, _) =>
        {
            FocusSelf();
            ReselectRequested?.Invoke(SourceId);
        };
        leftBtns.Children.Add(reselectButton);

        Grid.SetColumn(leftBtns, 0);
        btnRow.Children.Add(leftBtns);

        moreButton = new Button
        {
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

        Grid.SetRow(btnRow, 4);
        root.Children.Add(btnRow);

        focusRing.Child = root;
        Child = focusRing;

        MouseLeftButtonDown += (_, _) => FocusSelf();
        GotKeyboardFocus += (_, _) =>
        {
            // Snapshot dB ONCE at focus time so Narrator reads current dB without re-reading every 0.5s!
            focusedDbSnapshot = lastSnap?.Meter.DisplayDb;
            if (lastSnap is not null)
                AutomationProperties.SetName(this, BuildAccessibleName(lastSnap, focusedDbSnapshot));
            HeaderFocused?.Invoke(SourceId);
        };
        LostKeyboardFocus += (_, _) => focusedDbSnapshot = null;
    }

    private void FocusSelf()
    {
        if (!isRenaming)
            Focus();
        HeaderFocused?.Invoke(SourceId);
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
            if (TryHandleMenuEmergencyStop(menu, e.Key,
                (Keyboard.Modifiers & ModifierKeys.Control) != 0,
                (Keyboard.Modifiers & ModifierKeys.Shift) != 0,
                StopAllRequested,
                e.ImeProcessedKey))
            {
                e.Handled = true;
            }
        };

        var reselectItem = new MenuItem { Header = "選び直す" };
        reselectItem.Click += (_, _) => ReselectRequested?.Invoke(SourceId);

        var renameItem = new MenuItem { Header = "名前の変更（F2）" };
        // Defer BeginRename until after ContextMenu finishes closing and restoring focus.
        renameItem.Click += (_, _) => Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, BeginRename);

        var removeItem = new MenuItem { Header = "削除（Delete）" };
        removeItem.Click += (_, _) => RemoveRequested?.Invoke(SourceId);

        // Per m3-ui.md: Put "選び直す" at the top when row is lost/unassigned.
        if (lastSnap.NeedsReselect)
        {
            menu.Items.Add(reselectItem);
            menu.Items.Add(renameItem);
            menu.Items.Add(new Separator());
            menu.Items.Add(removeItem);
        }
        else
        {
            menu.Items.Add(renameItem);
            menu.Items.Add(reselectItem);
            menu.Items.Add(new Separator());
            menu.Items.Add(removeItem);
        }

        return menu;
    }

    internal static bool TryHandleMenuEmergencyStop(
        ContextMenu menu,
        Key key,
        bool ctrl,
        bool shift,
        Action? stopAll,
        Key imeProcessedKey = Key.None)
    {
        if (TableKeyboardRouter.IsEmergencyStopKey(key, imeProcessedKey, ctrl, shift))
        {
            menu.IsOpen = false;
            stopAll?.Invoke();
            return true;
        }
        return false;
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
            RenameCommitted?.Invoke(SourceId, text);
    }

    private void CancelRename()
    {
        if (!isRenaming)
            return;

        isRenaming = false;
        renameBox.Visibility = Visibility.Collapsed;
        nameText.Visibility = Visibility.Visible;
    }

    public void Update(SourceSnapshot snap, bool isFocused)
    {
        SourceSnapshot? prevSnap = lastSnap;
        bool structuralChanged = prevSnap is null ||
            prevSnap.Kind != snap.Kind ||
            prevSnap.Name != snap.Name ||
            prevSnap.Target != snap.Target ||
            prevSnap.RowMuted != snap.RowMuted ||
            prevSnap.RuntimeState != snap.RuntimeState ||
            prevSnap.StatusText != snap.StatusText ||
            prevSnap.NeedsReselect != snap.NeedsReselect ||
            prevSnap.HasParentChildWarning != snap.HasParentChildWarning ||
            prevSnap.LaunchTimeText != snap.LaunchTimeText ||
            lastIsFocused != isFocused;

        bool meterChanged = prevSnap is null || prevSnap.Meter != snap.Meter;

        if (!structuralChanged && !meterChanged)
            return;

        bool prevMuted = prevSnap?.RowMuted ?? !snap.RowMuted;
        SourceKind? prevKind = prevSnap?.Kind;
        bool prevNeedsReselect = prevSnap?.NeedsReselect ?? !snap.NeedsReselect;

        lastSnap = snap;
        lastIsFocused = isFocused;

        bool needAccessibleNameUpdate = structuralChanged;
        if (string.IsNullOrEmpty(snap.Meter.DisplayDb))
        {
            if (focusedDbSnapshot is not null)
            {
                focusedDbSnapshot = null;
                needAccessibleNameUpdate = true;
            }
        }
        else if (prevSnap is not null &&
            (prevSnap.Target != snap.Target ||
             prevSnap.RuntimeState != snap.RuntimeState ||
             prevSnap.NeedsReselect != snap.NeedsReselect))
        {
            if (IsKeyboardFocused || focusedDbSnapshot is not null)
            {
                focusedDbSnapshot = snap.Meter.DisplayDb;
                needAccessibleNameUpdate = true;
            }
        }

        if (structuralChanged)
        {
            if (prevKind != snap.Kind || prevNeedsReselect != snap.NeedsReselect)
            {
                iconHost.Content = Icons.CreateResourceBound(
                    snap.Kind == SourceKind.Microphone ? Icons.Microphone : Icons.AppWindow,
                    snap.NeedsReselect ? "WarnBrush" : "SubBrush",
                    "IconSizeMedium");
            }

            nameText.Text = snap.LaunchTimeText is not null
                ? $"{snap.Name}（{snap.LaunchTimeText}）"
                : snap.Name;
            nameText.ToolTip = nameText.Text;

            SetResourceReference(BackgroundProperty, snap.NeedsReselect ? "GoldBrush" : "HeadBrush");
            nameText.SetResourceReference(TextBlock.ForegroundProperty, snap.NeedsReselect ? "WarnBrush" : "InkBrush");

            if (isFocused)
                focusRing.SetResourceReference(BorderBrushProperty, "OnBrush");
            else
                focusRing.BorderBrush = Brushes.Transparent;

            if (!string.IsNullOrEmpty(snap.StatusText))
            {
                statusText.Text = snap.StatusText;
                statusText.Visibility = Visibility.Visible;
            }
            else
            {
                statusText.Text = string.Empty;
                statusText.Visibility = Visibility.Collapsed;
            }

            if (snap.HasParentChildWarning)
            {
                detailBadge.Text = "⚠ 重複";
                detailBadge.ToolTip = "親子関係にあるアプリが両方選ばれています（同じ音が2回入るおそれがあります）";
                detailBadge.Visibility = Visibility.Visible;
            }
            else
            {
                detailBadge.Text = string.Empty;
                detailBadge.Visibility = Visibility.Collapsed;
            }

            reselectButton.Visibility = snap.NeedsReselect ? Visibility.Visible : Visibility.Collapsed;

            if (prevMuted != snap.RowMuted)
            {
                TableCellControl.UpdateButtonVisual(
                    muteButton,
                    snap.RowMuted ? Icons.SpeakerMuted : Icons.SpeakerOn,
                    snap.RowMuted ? "ミュート" : null,
                    snap.RowMuted ? "PinkBrush" : "PaperBrush",
                    snap.RowMuted ? "MuteBrush" : "SubBrush",
                    snap.RowMuted ? "MuteBrush" : "EdgeBrush");
                muteButton.ToolTip = snap.RowMuted ? "行のミュートを解除（M / Space）" : "この行をミュート（M / Space）";
                AutomationProperties.SetName(muteButton, snap.RowMuted ? $"{snap.Name}は行でミュート中" : $"{snap.Name}の行をミュート");
            }

            AutomationProperties.SetName(moreButton, $"{snap.Name}のメニュー");
            AutomationProperties.SetName(reselectButton, $"{snap.Name}を選び直す");
        }

        if (meterChanged || structuralChanged)
        {
            meter.IsActive = !snap.NeedsReselect && !string.IsNullOrEmpty(snap.Meter.DisplayDb);
            meter.BarDb = snap.Meter.BarDb;
            dbText.Text = snap.Meter.DisplayDb;
            dbText.Visibility = string.IsNullOrEmpty(snap.Meter.DisplayDb) ? Visibility.Hidden : Visibility.Visible;
            dbText.SetResourceReference(
                TextBlock.ForegroundProperty,
                snap.Meter.DisplayDb == "無音" ? "SubBrush" : "InkBrush");
            dbText.FontWeight = snap.Meter.DisplayDb == "無音" ? FontWeights.Normal : FontWeights.SemiBold;
        }

        // Update AutomationProperties.Name ONLY on structural changes or when stale focused dB is cleared
        // (never on steady-state 0.5s meter ticks!).
        if (needAccessibleNameUpdate)
        {
            string? db = IsKeyboardFocused || focusedDbSnapshot is not null ? focusedDbSnapshot : snap.Meter.DisplayDb;
            AutomationProperties.SetName(this, BuildAccessibleName(snap, db));
        }
    }

    internal void SimulateFocusSnapshotForTests(string? dbSnapshot)
    {
        focusedDbSnapshot = dbSnapshot;
        if (lastSnap is not null)
            AutomationProperties.SetName(this, BuildAccessibleName(lastSnap, focusedDbSnapshot));
    }

    internal ContentPresenter IconHostForTests => iconHost;

    public static string BuildAccessibleName(SourceSnapshot snap, string? dbOverride = null)
    {
        var parts = new List<string>
        {
            snap.Name,
            snap.Kind == SourceKind.Microphone ? "マイク" : "アプリ"
        };
        if (snap.RowMuted)
            parts.Add("行でミュート中");
        if (!string.IsNullOrEmpty(snap.StatusText))
            parts.Add(snap.StatusText);
        if (snap.HasParentChildWarning)
            parts.Add("注意：親子関係にあるアプリが両方選ばれています");
        string? db = dbOverride ?? snap.Meter.DisplayDb;
        if (!string.IsNullOrEmpty(db))
            parts.Add(db);
        return string.Join("、", parts);
    }

    protected override AutomationPeer OnCreateAutomationPeer() =>
        new SourceHeaderAutomationPeer(this);

    private sealed class SourceHeaderAutomationPeer(SourceHeaderControl owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.HeaderItem;
        protected override string GetClassNameCore() => nameof(SourceHeaderControl);
        protected override string GetNameCore()
        {
            if (owner.lastSnap is not null)
            {
                string? db = owner.IsKeyboardFocused || owner.focusedDbSnapshot is not null
                    ? owner.focusedDbSnapshot
                    : owner.lastSnap.Meter.DisplayDb;
                return BuildAccessibleName(owner.lastSnap, db);
            }
            return base.GetNameCore();
        }
    }
}
