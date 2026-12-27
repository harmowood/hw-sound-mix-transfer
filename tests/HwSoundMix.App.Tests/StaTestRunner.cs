using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace HwSoundMix.App.Tests;

internal static class StaTestRunner
{
    public static void Run(Action action)
    {
        ExceptionDispatchInfo? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(
                    new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                action();
            }
            catch (Exception ex)
            {
                captured = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join();
        captured?.Throw();
    }

    public static void PumpDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.Background,
            new DispatcherOperationCallback(_ =>
            {
                frame.Continue = false;
                return null;
            }),
            null);
        Dispatcher.PushFrame(frame);
    }

    /// <summary>
    /// Renders MainWindow offscreen at 2x DPI (192 DPI) via RenderTargetBitmap without showing a desktop window.
    /// Writes a PNG file ONLY when outputDirectory is non-null (typically from HW_UI_SCREENSHOT_DIR).
    /// </summary>
    public static RenderTargetBitmap RenderWindowOffscreen(
        MainWindow window,
        double width,
        double height,
        string? outputDirectory = null,
        string? fileName = null)
    {
        window.Width = width;
        window.Height = height;
        window.UpdateColumnWidthsForWidth(width);

        var root = (UIElement)window.Content;
        window.Content = null;

        var host = new Border
        {
            Width = width,
            Height = height,
            Background = window.Background,
            Child = root
        };
        host.Resources.MergedDictionaries.Add(window.Resources);
        host.SetValue(System.Windows.Documents.TextElement.FontFamilyProperty, window.FontFamily);
        host.SetValue(System.Windows.Documents.TextElement.FontSizeProperty, window.TryFindResource("FontBody") ?? 14.0);
        TextOptions.SetTextFormattingMode(host, TextFormattingMode.Ideal);
        TextOptions.SetTextRenderingMode(host, TextRenderingMode.Grayscale);

        try
        {
            host.Measure(new Size(width, height));
            host.Arrange(new Rect(0, 0, width, height));
            host.UpdateLayout();

            // Re-sync column widths with measured ScrollViewer width and re-layout cleanly.
            window.UpdateColumnWidthsForWidth(width);
            host.Measure(new Size(width, height));
            host.Arrange(new Rect(0, 0, width, height));
            host.UpdateLayout();

            const double scale = 2.0;
            var rtb = new RenderTargetBitmap(
                (int)Math.Ceiling(width * scale),
                (int)Math.Ceiling(height * scale),
                96.0 * scale,
                96.0 * scale,
                PixelFormats.Pbgra32);
            rtb.Render(host);

            if (!string.IsNullOrWhiteSpace(outputDirectory) && !string.IsNullOrWhiteSpace(fileName))
            {
                Directory.CreateDirectory(outputDirectory);
                string fullPath = Path.Combine(outputDirectory, fileName);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(rtb));
                using var fs = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None);
                encoder.Save(fs);
            }

            return rtb;
        }
        finally
        {
            host.Child = null;
            window.Content = root;
        }
    }

    /// <summary>
    /// Hosts MainWindow's visual tree inside a laid-out offscreen Border so tests can measure exact
    /// element positions, ScrollViewer offsets, MouseWheel routing, and BringIntoView without showing a window.
    /// </summary>
    public static void RunInOffscreenHost(
        MainWindow window,
        double width,
        double height,
        Action<Border, Action<double, double>> body)
    {
        window.Width = width;
        window.Height = height;

        var root = (UIElement)window.Content;
        window.Content = null;

        var host = new Border
        {
            Width = width,
            Height = height,
            Background = window.Background,
            Child = root
        };
        host.Resources.MergedDictionaries.Add(window.Resources);
        host.SetValue(System.Windows.Documents.TextElement.FontFamilyProperty, window.FontFamily);
        host.SetValue(System.Windows.Documents.TextElement.FontSizeProperty, window.TryFindResource("FontBody") ?? 14.0);

        void Relayout(double w, double h)
        {
            window.Width = w;
            window.Height = h;
            host.Width = w;
            host.Height = h;
            window.UpdateColumnWidthsForWidth(w);
            host.Measure(new Size(w, h));
            host.Arrange(new Rect(0, 0, w, h));
            host.UpdateLayout();
            window.UpdateColumnWidthsForWidth(w);
            host.Measure(new Size(w, h));
            host.Arrange(new Rect(0, 0, w, h));
            host.UpdateLayout();
            PumpDispatcher();
            host.UpdateLayout();
        }

        try
        {
            Relayout(width, height);
            body(host, Relayout);
        }
        finally
        {
            host.Child = null;
            window.Content = root;
        }
    }
}
