using System.Windows;
using System.Windows.Media;

namespace HwSoundMix.App.Controls;

/// <summary>
/// Lightweight segmented level meter (-60 dBFS to 0 dBFS) matching the visual mock.
/// Uses OnRender to avoid allocating child UIElements during 50 ms updates.
/// </summary>
internal sealed class SegmentedMeter : FrameworkElement
{
    public static readonly DependencyProperty BarDbProperty = DependencyProperty.Register(
        nameof(BarDb),
        typeof(double),
        typeof(SegmentedMeter),
        new FrameworkPropertyMetadata(-60.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
        nameof(IsActive),
        typeof(bool),
        typeof(SegmentedMeter),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FillBrushProperty = DependencyProperty.Register(
        nameof(FillBrush),
        typeof(Brush),
        typeof(SegmentedMeter),
        new FrameworkPropertyMetadata(Brushes.SeaGreen, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty EmptyBrushProperty = DependencyProperty.Register(
        nameof(EmptyBrush),
        typeof(Brush),
        typeof(SegmentedMeter),
        new FrameworkPropertyMetadata(Brushes.LightGray, FrameworkPropertyMetadataOptions.AffectsRender));

    public double BarDb
    {
        get => (double)GetValue(BarDbProperty);
        set => SetValue(BarDbProperty, value);
    }

    public bool IsActive
    {
        get => (bool)GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    public Brush FillBrush
    {
        get => (Brush)GetValue(FillBrushProperty);
        set => SetValue(FillBrushProperty, value);
    }

    public Brush EmptyBrush
    {
        get => (Brush)GetValue(EmptyBrushProperty);
        set => SetValue(EmptyBrushProperty, value);
    }

    public SegmentedMeter()
    {
        Height = 7;
        MinWidth = 40;
        IsHitTestVisible = false;
        SetResourceReference(FillBrushProperty, "LevelBrush");
        SetResourceReference(EmptyBrushProperty, "RailBrush");
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 2 || h <= 1)
            return;

        const double segWidth = 5.0;
        const double gap = 2.0;
        const double pitch = segWidth + gap;
        int count = Math.Max(4, (int)Math.Floor((w + gap) / pitch));

        double normalized = IsActive ? Math.Clamp((BarDb + 60.0) / 60.0, 0.0, 1.0) : 0.0;
        int litCount = (int)Math.Round(normalized * count);

        Brush onBrush = FillBrush ?? Brushes.SeaGreen;
        Brush offBrush = EmptyBrush ?? Brushes.LightGray;

        for (int i = 0; i < count; i++)
        {
            double x = i * pitch;
            if (x + segWidth > w + 0.5)
                break;

            dc.DrawRectangle(i < litCount ? onBrush : offBrush, null, new Rect(x, 0, segWidth, h));
        }
    }
}
