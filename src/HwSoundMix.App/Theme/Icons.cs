using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;

namespace HwSoundMix.App.Theme;

/// <summary>
/// Hand-authored simple geometric icons drawn with WPF Path (24x24 viewbox).
/// Uses Stretch.None inside the 24x24 Canvas so icon padding/centering is preserved.
/// Icon dimensions bind to dynamic resources so 200% text scaling scales icons too.
/// </summary>
internal static class Icons
{
    public static readonly Geometry StatusSending = Freeze("M4,11 L4,13 M9,7 L9,17 M14,4 L14,20 M19,8 L19,16");
    public static readonly Geometry StatusChecking = Freeze("M6,12 A6,6 0 1 1 18,12 A6,6 0 1 1 6,12 M10,12 A2,2 0 1 1 14,12 A2,2 0 1 1 10,12");
    public static readonly Geometry StatusPreview = Freeze("M4,17 A8,8 0 0 1 20,17 M4,17 L20,17 M12,17 L16.5,10.5 M12,17 A1.2,1.2 0 1 1 12,16.99");
    public static readonly Geometry StatusStopped = Freeze("M6,6 L18,6 L18,18 L6,18 Z");
    public static readonly Geometry StatusError = Freeze("M12,4 L21,19 L3,19 Z M12,10 L12,14 M12,16.5 L12,17.2");

    public static readonly Geometry Microphone = Freeze("M9.5,5 A2.5,2.5 0 0 1 14.5,5 L14.5,11 A2.5,2.5 0 0 1 9.5,11 Z M6.5,11 A5.5,5.5 0 0 0 17.5,11 M12,16.5 L12,20 M9,20 L15,20");
    // Single generic application window icon used for all app sources per m3-ui.md.
    public static readonly Geometry AppWindow = Freeze("M4,5 L20,5 L20,19 L4,19 Z M4,9 L20,9 M7,7 L7.5,7 M10,7 L10.5,7");
    public static readonly Geometry VirtualMicArrow = Freeze("M4,12 L19,12 M14,7 L19,12 L14,17");
    public static readonly Geometry Headphones = Freeze("M5,15 L5,12 A7,7 0 0 1 19,12 L19,15 M4,13 L8,13 L8,19 L5.5,19 A1.5,1.5 0 0 1 4,17.5 Z M20,13 L16,13 L16,19 L18.5,19 A1.5,1.5 0 0 0 20,17.5 Z");

    public static readonly Geometry SpeakerOn = Freeze("M4,10 L8,10 L13,6 L13,18 L8,14 L4,14 Z M16,9.5 A4,4 0 0 1 16,14.5 M18.5,7 A7.5,7.5 0 0 1 18.5,17");
    public static readonly Geometry SpeakerMuted = Freeze("M4,10 L8,10 L13,6 L13,18 L8,14 L4,14 Z M16,9 L21,15 M21,9 L16,15");

    public static readonly Geometry LockOpen = Freeze("M6,11 L18,11 L18,20 L6,20 Z M8.5,11 L8.5,7.5 A3.5,3.5 0 0 1 15.2,6.2");
    public static readonly Geometry LockClosed = Freeze("M6,11 L18,11 L18,20 L6,20 Z M8.5,11 L8.5,8 A3.5,3.5 0 0 1 15.5,8 L15.5,11 M12,14.5 L12,17");

    public static readonly Geometry MoreDots = Freeze("M6,12 A1.2,1.2 0 1 1 6,11.99 M12,12 A1.2,1.2 0 1 1 12,11.99 M18,12 A1.2,1.2 0 1 1 18,11.99");
    public static readonly Geometry Plus = Freeze("M12,5 L12,19 M5,12 L19,12");
    public static readonly Geometry SaveDisk = Freeze("M5,4 L16,4 L19,7 L19,20 L5,20 Z M8,4 L8,9 L15,9 L15,4 M8,20 L8,13 L16,13 L16,20");
    public static readonly Geometry SettingsSliders = Freeze("M4,8 L9,8 M13,8 L20,8 M11,6 A2,2 0 1 1 11,10 A2,2 0 1 1 11,6 M4,16 L13,16 M17,16 L20,16 M15,14 A2,2 0 1 1 15,18 A2,2 0 1 1 15,14");
    public static readonly Geometry StopSquare = Freeze("M6,6 L18,6 L18,18 L6,18 Z");
    public static readonly Geometry RecordDot = Freeze("M5,12 A7,7 0 1 1 19,12 A7,7 0 1 1 5,12 Z");
    public static readonly Geometry PlayTriangle = Freeze("M7,5 L19,12 L7,19 Z");
    public static readonly Geometry UndoArrow = Freeze("M9,6 L4,10 L9,14 M5,10 L14,10 A5,5 0 0 1 19,15 L19,18");
    public static readonly Geometry WarningTriangle = Freeze("M12,4 L21,19 L3,19 Z M12,10 L12,14 M12,16.5 L12,17.2");
    public static readonly Geometry ChevronDown = Freeze("M6,9 L12,15 L18,9");

    public static Viewbox Create(
        Geometry data,
        string sizeKey = "IconSizeSmall",
        bool filled = false,
        double strokeThickness = 1.8)
    {
        var path = new Path
        {
            Data = data,
            Stretch = Stretch.None,
            StrokeThickness = filled ? 0 : strokeThickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            IsHitTestVisible = false
        };

        var binding = new Binding("Foreground")
        {
            RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Control), 1)
        };
        path.SetBinding(filled ? Shape.FillProperty : Shape.StrokeProperty, binding);

        return WrapInSizedViewbox(path, sizeKey);
    }

    public static Viewbox CreateResourceBound(
        Geometry data,
        string brushKey,
        string sizeKey = "IconSizeMedium",
        bool filled = false,
        double strokeThickness = 1.8)
    {
        var path = new Path
        {
            Data = data,
            Stretch = Stretch.None,
            StrokeThickness = filled ? 0 : strokeThickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            IsHitTestVisible = false
        };

        path.SetResourceReference(filled ? Shape.FillProperty : Shape.StrokeProperty, brushKey);

        return WrapInSizedViewbox(path, sizeKey);
    }

    private static Viewbox WrapInSizedViewbox(Path path, string sizeKey)
    {
        var vb = new Viewbox
        {
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            IsHitTestVisible = false,
            Child = new Canvas
            {
                Width = 24,
                Height = 24,
                Children = { path }
            }
        };
        vb.SetResourceReference(FrameworkElement.WidthProperty, sizeKey);
        vb.SetResourceReference(FrameworkElement.HeightProperty, sizeKey);
        return vb;
    }

    private static Geometry Freeze(string data)
    {
        Geometry g = Geometry.Parse(data);
        g.Freeze();
        return g;
    }
}
