using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Input;
using System.Windows.Media;

namespace HwSoundMix.App.Controls;

/// <summary>
/// Horizontal 0-200% (5% step) mixer fader matching light.png.
/// Intentionally ignores MouseWheel so wheel scrolling always scrolls the table (per m3-ui.md).
/// </summary>
internal sealed class VolumeBarControl : FrameworkElement
{
    private bool isDragging;
    private int percent = 100;
    private bool isLocked;
    private bool isDimmed;

    public event Action<int>? VolumeChanged;

    public int VolumePercent
    {
        get => percent;
        set
        {
            int clamped = Math.Clamp((int)Math.Round(value / 5.0) * 5, 0, 200);
            if (percent == clamped)
                return;
            percent = clamped;
            InvalidateVisual();
        }
    }

    public bool IsLocked
    {
        get => isLocked;
        set
        {
            if (isLocked == value)
                return;
            isLocked = value;
            Cursor = isLocked ? Cursors.Arrow : Cursors.Hand;
            InvalidateVisual();
        }
    }

    public bool IsDimmed
    {
        get => isDimmed;
        set
        {
            if (isDimmed == value)
                return;
            isDimmed = value;
            InvalidateVisual();
        }
    }

    public VolumeBarControl()
    {
        Height = 22;
        MinWidth = 60;
        Cursor = Cursors.Hand;
        Focusable = false; // Keyboard operates on the containing cell unit per m3-ui.md.
        SnapsToDevicePixels = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (isLocked)
            return;

        isDragging = true;
        CaptureMouse();
        UpdateFromPoint(e.GetPosition(this).X);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!isDragging || isLocked)
            return;

        UpdateFromPoint(e.GetPosition(this).X);
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!isDragging)
            return;

        isDragging = false;
        ReleaseMouseCapture();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        isDragging = false;
    }

    // Explicitly do NOT handle MouseWheel so it bubbles up to the table ScrollViewer!

    private void UpdateFromPoint(double x)
    {
        double pad = 7.0;
        double trackWidth = Math.Max(1.0, ActualWidth - pad * 2);
        double ratio = Math.Clamp((x - pad) / trackWidth, 0.0, 1.0);
        int stepped = Math.Clamp((int)Math.Round(ratio * 200.0 / 5.0) * 5, 0, 200);
        if (stepped != percent)
        {
            percent = stepped;
            InvalidateVisual();
            VolumeChanged?.Invoke(stepped);
        }
    }

    internal void SetVolumeFromAutomation(int value)
    {
        if (isLocked)
            return;
        int stepped = Math.Clamp((int)Math.Round(value / 5.0) * 5, 0, 200);
        if (stepped != percent)
        {
            percent = stepped;
            InvalidateVisual();
            VolumeChanged?.Invoke(stepped);
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 16 || h <= 6)
            return;

        const double thumbW = 14.0;
        const double thumbH = 16.0;
        const double railH = 6.0;
        double pad = thumbW / 2.0;
        double trackW = Math.Max(1.0, w - thumbW);
        double cy = h / 2.0;

        Brush railBrush = GetBrush("RailBrush", Brushes.LightGray);
        Brush activeBrush = (isDimmed || isLocked)
            ? GetBrush("QuietBrush", Brushes.Gray)
            : GetBrush("OnBrush", Brushes.Teal);
        Brush paperBrush = GetBrush(isDimmed ? "OffBrush" : "PaperBrush", Brushes.White);

        // Background rail
        dc.DrawRoundedRectangle(railBrush, null, new Rect(pad, cy - railH / 2.0, trackW, railH), 3.0, 3.0);

        // Filled portion
        double ratio = percent / 200.0;
        double fillW = trackW * ratio;
        if (fillW > 0.5)
            dc.DrawRoundedRectangle(activeBrush, null, new Rect(pad, cy - railH / 2.0, fillW, railH), 3.0, 3.0);

        // 100% center tick mark (subtle)
        double midX = pad + trackW * 0.5;
        var tickPen = new Pen(GetBrush("EdgeBrush", Brushes.DarkGray), 1.0);
        dc.DrawLine(tickPen, new Point(midX, cy - railH / 2.0 - 2), new Point(midX, cy - railH / 2.0));

        // Thumb
        double thumbX = pad + fillW - thumbW / 2.0;
        double thumbY = cy - thumbH / 2.0;
        if (isDimmed)
        {
            // Hollow thumb when dimmed/muted (matching light.png!)
            var borderPen = new Pen(activeBrush, 2.0);
            dc.DrawRoundedRectangle(paperBrush, borderPen, new Rect(thumbX, thumbY, thumbW, thumbH), 4.5, 4.5);
        }
        else
        {
            var haloPen = new Pen(paperBrush, 2.0);
            dc.DrawRoundedRectangle(activeBrush, haloPen, new Rect(thumbX, thumbY, thumbW, thumbH), 4.5, 4.5);
        }
    }

    private Brush GetBrush(string key, Brush fallback) =>
        TryFindResource(key) as Brush ?? fallback;

    protected override AutomationPeer OnCreateAutomationPeer() =>
        new VolumeBarAutomationPeer(this);

    private sealed class VolumeBarAutomationPeer(VolumeBarControl owner)
        : FrameworkElementAutomationPeer(owner), IRangeValueProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Slider;
        protected override string GetClassNameCore() => nameof(VolumeBarControl);

        public override object? GetPattern(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.RangeValue ? this : base.GetPattern(patternInterface);

        public bool IsReadOnly => owner.IsLocked;
        public double LargeChange => 10;
        public double Maximum => 200;
        public double Minimum => 0;
        public double SmallChange => 5;
        public double Value => owner.VolumePercent;

        public void SetValue(double value)
        {
            if (owner.IsLocked)
                throw new InvalidOperationException("Volume is locked.");
            owner.SetVolumeFromAutomation((int)Math.Round(value));
        }
    }
}
