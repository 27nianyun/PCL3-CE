using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace PCL;

/// <summary>
///     骨架屏占位块。底色跟随主题，表面有一道缓慢扫过的高光，用于内容加载中的占位。
/// </summary>
public class MySkeleton : Border
{
    private readonly Rectangle _shimmer;
    private readonly List<GradientStop> _stops = new(3);
    private bool _started;

    public MySkeleton()
    {
        CornerRadius = new CornerRadius(6);
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
        MinHeight = 12d;
        IsHitTestVisible = false;
        SetResourceReference(BackgroundProperty, "ColorBrushGray6");

        var baseColor = Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF);
        var highlight = Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF);
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0d, 0d),
            EndPoint = new Point(1d, 0d),
            MappingMode = BrushMappingMode.RelativeToBoundingBox
        };
        _stops.Add(new GradientStop(baseColor, -0.6d));
        _stops.Add(new GradientStop(highlight, -0.35d));
        _stops.Add(new GradientStop(baseColor, -0.1d));
        foreach (var stop in _stops)
            brush.GradientStops.Add(stop);

        _shimmer = new Rectangle
        {
            Fill = brush,
            RadiusX = 6d,
            RadiusY = 6d,
            IsHitTestVisible = false
        };
        Child = _shimmer;

        Loaded += OnLoaded;
        Unloaded += (_, _) => Stop();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_started || !ModMotion.IsEnabled)
            return;
        _started = true;

        for (var i = 0; i < _stops.Count; i++)
        {
            var animation = new DoubleAnimation
            {
                From = -0.6d,
                To = 1.4d,
                Duration = new Duration(TimeSpan.FromSeconds(1.4d)),
                BeginTime = TimeSpan.FromMilliseconds(i * 90d),
                RepeatBehavior = RepeatBehavior.Forever
            };
            _stops[i].BeginAnimation(GradientStop.OffsetProperty, animation);
        }
    }

    private void Stop()
    {
        if (!_started)
            return;
        _started = false;
        foreach (var stop in _stops)
            stop.BeginAnimation(GradientStop.OffsetProperty, null);
    }
}
