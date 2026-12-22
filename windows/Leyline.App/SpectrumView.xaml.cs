// SPDX-License-Identifier: Apache-2.0

using System.Runtime.InteropServices.WindowsRuntime;
using Leyline.Client;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Leyline.App;

/// <summary>The spectrum over the waterfall. A click tunes, the wheel zooms, a double tap shows it all.</summary>
public sealed partial class SpectrumView : UserControl
{
    private const int MaxSide = 4096;

    private readonly Lock gate = new();
    private SpectrumPicture? picture;
    private byte[] shown = [];
    private WriteableBitmap? bitmap;
    private SpectrumRow? row;
    private Viewport view;
    private double? tunedHz;
    private double bandwidthHz;
    private bool drawing;

    public SpectrumView()
    {
        InitializeComponent();
        Surface.SizeChanged += (_, _) => Resize();
        Surface.PointerMoved += (_, e) => ShowPointer(e);
        Surface.PointerExited += (_, _) => Pointer.Visibility = Visibility.Collapsed;
        Surface.PointerWheelChanged += OnWheel;
        Surface.Tapped += (_, e) =>
        {
            if (row is not null)
            {
                TuneRequested?.Invoke(Viewport.Snap(view.HzAt(e.GetPosition(Surface).X / Surface.ActualWidth)));
            }
        };
        Surface.DoubleTapped += (_, _) => SetView(row is { } r ? Viewport.Whole(r) : default);
    }

    /// <summary>The frequency clicked, on the band's step.</summary>
    public event Action<ulong>? TuneRequested;

    /// <summary>What to say when there is no spectrum; null hides it.</summary>
    public string? EmptyText
    {
        set
        {
            Empty.Text = value ?? "";
            Picture.Opacity = value is null ? 1 : 0.25;
        }
    }

    public void SetChannel(double? hz, double width)
    {
        lock (gate)
        {
            (tunedHz, bandwidthHz) = (hz, width);
        }
    }

    /// <summary>Draws a row. Called on the stream's thread; only the finished pixels go to the window's.</summary>
    public void Add(SpectrumRow next)
    {
        lock (gate)
        {
            var moved = row is null || row.CenterHz != next.CenterHz || row.SpanHz != next.SpanHz;
            row = next;
            var within = view.Within(next);
            moved |= within != view;
            view = within;
            picture?.Draw(next, view, tunedHz, bandwidthHz);
            if (moved)
            {
                DispatcherQueue.TryEnqueue(DrawAxis);
            }
            // A window that is behind skips pictures instead of queueing them.
            if (drawing || picture is null)
            {
                return;
            }
            drawing = true;
        }
        DispatcherQueue.TryEnqueue(Present);
    }

    private void Present()
    {
        lock (gate)
        {
            drawing = false;
            if (picture is null || bitmap is null)
            {
                return;
            }
            Buffer.BlockCopy(picture.Pixels, 0, shown, 0, shown.Length);
        }
        shown.CopyTo(0, bitmap.PixelBuffer, 0, shown.Length);
        bitmap.Invalidate();
    }

    private void Resize()
    {
        var scale = XamlRoot?.RasterizationScale ?? 1;
        var width = (int)Math.Clamp(Surface.ActualWidth * scale, 1, MaxSide);
        var height = (int)Math.Clamp(Surface.ActualHeight * scale, 4, MaxSide);
        lock (gate)
        {
            if (picture?.Width == width && picture.Height == height)
            {
                return;
            }
            picture = new SpectrumPicture(width, height);
            shown = new byte[picture.Pixels.Length * 4];
            bitmap = new WriteableBitmap(width, height);
        }
        Picture.Source = bitmap;
        Present();
        DrawAxis();
    }

    private void DrawAxis()
    {
        Axis.Children.Clear();
        foreach (var hz in view.Ticks((int)(Axis.ActualWidth / 90)))
        {
            var label = new TextBlock
            {
                Text = Frequency.Text(hz),
                FontSize = 11,
                Foreground = (Brush)Application.Current.Resources["Quiet"],
            };
            label.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            var left = view.FractionOf(hz) * Axis.ActualWidth - label.DesiredSize.Width / 2;
            Canvas.SetLeft(label, Math.Clamp(left, 0, Math.Max(0, Axis.ActualWidth - label.DesiredSize.Width)));
            Canvas.SetTop(label, 3);
            Axis.Children.Add(label);
        }
    }

    private void SetView(Viewport next)
    {
        lock (gate)
        {
            view = next;
        }
        DrawAxis();
    }

    private void OnWheel(object sender, PointerRoutedEventArgs e)
    {
        if (row is not { } r)
        {
            return;
        }
        var point = e.GetCurrentPoint(Surface);
        var factor = Math.Pow(0.8, point.Properties.MouseWheelDelta / 120.0);
        SetView(view.Zoom(factor, point.Position.X / Surface.ActualWidth, r));
        ShowPointer(e);
        e.Handled = true;
    }

    private void ShowPointer(PointerRoutedEventArgs e)
    {
        if (row is null)
        {
            return;
        }
        var at = e.GetCurrentPoint(Surface).Position;
        PointerText.Text = Frequency.Text(Viewport.Snap(view.HzAt(at.X / Surface.ActualWidth))) + " MHz";
        Pointer.Margin = new Thickness(Math.Min(at.X + 12, Math.Max(0, Surface.ActualWidth - 110)), Math.Max(0, at.Y - 28), 0, 0);
        Pointer.Visibility = Visibility.Visible;
    }
}
