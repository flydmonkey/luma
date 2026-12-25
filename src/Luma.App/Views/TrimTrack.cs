using Luma.Core.Library;
using Luma.Media;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;
using Windows.UI;

namespace Luma.App.Views;

/// <summary>Drag either outside grip to trim, or drag within the strip to scrub.</summary>
internal sealed class TrimTrack
{
    private const int Frames = 7;
    private const double Grip = 14;
    private const double Height = 60;
    private readonly TrimSelection _selection;
    private readonly Canvas _overlay = new() { Background = Brush(0, 0, 0, 0) };
    private readonly Image[] _images = new Image[Frames];
    private readonly Border _left = Shade();
    private readonly Border _right = Shade();
    private readonly Border _outline = new() { BorderBrush = Accent(), BorderThickness = new Thickness(0, 3, 0, 3) };
    private readonly Border _in = Handle();
    private readonly Border _out = Handle();
    private readonly Border _playhead = new() { Background = Brush(255, 255, 255, 255) };
    private readonly List<(Border Tick, TimeSpan At)> _marks = [];
    private uint? _pointer;
    private bool? _dragStart;
    public Grid Root { get; } = new() { Height = Height };
    public TimeSpan Cursor { get; private set; }
    public event Action<TimeSpan, bool>? Scrubbed;

    public TrimTrack(TrimSelection selection, IReadOnlyList<RecordingBookmark> marks)
    {
        _selection = selection;
        var frames = new Grid { Margin = new Thickness(Grip, 0, Grip, 0) };
        for (var i = 0; i < Frames; i++)
        {
            frames.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var cell = new Grid { Background = i % 2 == 0 ? Brush(255, 38, 50, 67) : Brush(255, 48, 62, 82) };
            var point = SampleTime(i);
            cell.Children.Add(new TextBlock
            {
                Text = point.TotalHours >= 1 ? $"{(int)point.TotalHours}:{point.Minutes:00}" :
                    $"{point.Minutes}:{point.Seconds:00}",
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Foreground = Brush(255, 238, 244, 252), FontSize = 11
            });
            cell.Children.Add(_images[i] = new Image { Stretch = Stretch.UniformToFill });
            Grid.SetColumn(cell, i);
            frames.Children.Add(cell);
        }
        Root.Children.Add(frames);
        Root.Children.Add(_overlay);
        _overlay.Children.Add(_left);
        _overlay.Children.Add(_right);
        foreach (var mark in marks.Take(256))
        {
            var tick = new Border { Background = Brush(255, 255, 192, 63) };
            _marks.Add((tick, mark.Position));
            _overlay.Children.Add(tick);
        }
        _overlay.Children.Add(_outline);
        _overlay.Children.Add(_playhead);
        _overlay.Children.Add(_in);
        _overlay.Children.Add(_out);
        _overlay.SizeChanged += (_, _) => Draw();
        _overlay.PointerPressed += Pressed;
        _overlay.PointerMoved += (_, e) => { if (_pointer == e.Pointer.PointerId) Drag(e); };
        _overlay.PointerReleased += (_, e) =>
        {
            if (_pointer != e.Pointer.PointerId) return;
            Drag(e);
            _overlay.ReleasePointerCapture(e.Pointer);
            _pointer = null;
        };
        _overlay.PointerCaptureLost += (_, _) => _pointer = null;
        _overlay.PointerCanceled += (_, _) => _pointer = null;
    }

    private TimeSpan SampleTime(int index) => _selection.Position((index + .5) / Frames);
    private double Width => Math.Max(1, _overlay.ActualWidth - 2 * Grip);
    private double X(TimeSpan time) => Grip + Width * time.Ticks / _selection.Duration.Ticks;

    private void Pressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(_overlay);
        if (_pointer is not null || !point.Properties.IsLeftButtonPressed || !_overlay.CapturePointer(e.Pointer)) return;
        _pointer = e.Pointer.PointerId;
        var x = point.Position.X;
        var left = Math.Abs(x - (X(_selection.Start) - Grip / 2));
        var right = Math.Abs(x - (X(_selection.End) + Grip / 2));
        _dragStart = Math.Min(left, right) <= Grip ? left <= right : null;
        if (_dragStart is null) Drag(e);
        else
        {
            _gripOffset = x - X(_dragStart.Value ? _selection.Start : _selection.End);
            e.Handled = true;
        }
    }

    private double _gripOffset;
    private void Drag(PointerRoutedEventArgs e)
    {
        var x = e.GetCurrentPoint(_overlay).Position.X - Grip;
        var at = _dragStart is { } start ? _selection.Drag(start, (x - _gripOffset) / Width) :
            _selection.Position(x / Width);
        SetCursor(at);
        Scrubbed?.Invoke(at, _dragStart.HasValue);
        e.Handled = true;
    }

    public void SetCursor(TimeSpan time)
    {
        Cursor = time < TimeSpan.Zero ? TimeSpan.Zero : time > _selection.Duration ? _selection.Duration : time;
        Draw();
    }

    private void Draw()
    {
        var start = X(_selection.Start);
        var end = X(_selection.End);
        Place(_left, Grip, start - Grip);
        Place(_right, end, Grip + Width - end);
        Place(_outline, start, end - start);
        Place(_in, start - Grip, Grip);
        Place(_out, end, Grip);
        Place(_playhead, X(Cursor) - 1, 2);
        foreach (var (tick, time) in _marks) Place(tick, X(time) - 1, 2, 13);
    }

    private static void Place(Border item, double x, double width, double height = Height)
    {
        Canvas.SetLeft(item, x);
        item.Width = Math.Max(0, width);
        item.Height = height;
    }

    private static SolidColorBrush Brush(byte a, byte r, byte g, byte b) => new(Color.FromArgb(a, r, g, b));
    private static SolidColorBrush Accent() => Brush(255, 90, 220, 207);
    private static Border Shade() => new() { Background = Brush(175, 0, 0, 0) };
    private static Border Handle() => new()
    {
        Background = Accent(), CornerRadius = new CornerRadius(3),
        Child = new Border { Width = 3, Height = 21, CornerRadius = new CornerRadius(2), Background = Brush(255, 19, 63, 69) }
    };

    public async Task PopulateAsync(string path, CancellationToken token)
    {
        for (var i = 0; i < Frames; ++i)
        {
            try
            {
                var time = SampleTime(i);
                var jpeg = await Task.Run(() => TimelineThumbnails.ReadAsync(path, time, token), token);
                if (jpeg is null) continue;
                using var stream = new InMemoryRandomAccessStream();
                using (var writer = new DataWriter(stream))
                {
                    writer.WriteBytes(jpeg);
                    await writer.StoreAsync().AsTask(token);
                    writer.DetachStream();
                }
                stream.Seek(0);
                var image = new BitmapImage();
                await image.SetSourceAsync(stream).AsTask(token);
                if (!token.IsCancellationRequested) _images[i].Source = image;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning("Timeline preview unavailable: {0}", ex.Message);
                return;
            }
        }
    }
}
