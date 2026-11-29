using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using PCL.Core.App;

namespace PCL;

/// <summary>
///     全局光标效果层：指针响应背景、光标聚光灯、光标拖尾、自定义光标（光环 + 圆点）。
///     该层覆盖整个窗口且不参与命中测试，仅用一次自绘完成全部绘制，避免多个动画组造成的掉帧。
/// </summary>
public class CursorEffectsHost : FrameworkElement
{
    #region 依赖属性

    public static readonly DependencyProperty TintProperty = DependencyProperty.Register(
        nameof(Tint), typeof(Color), typeof(CursorEffectsHost),
        new FrameworkPropertyMetadata(Color.FromRgb(0x13, 0x70, 0xF3), FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>效果主色，默认取 PCL 主题蓝。</summary>
    public Color Tint
    {
        get => (Color)GetValue(TintProperty);
        set => SetValue(TintProperty, value);
    }

    public static readonly DependencyProperty SpotlightRadiusProperty = DependencyProperty.Register(
        nameof(SpotlightRadius), typeof(double), typeof(CursorEffectsHost),
        new FrameworkPropertyMetadata(260d, FrameworkPropertyMetadataOptions.AffectsRender));

    public double SpotlightRadius
    {
        get => (double)GetValue(SpotlightRadiusProperty);
        set => SetValue(SpotlightRadiusProperty, value);
    }

    public static readonly DependencyProperty SpotlightOpacityProperty = DependencyProperty.Register(
        nameof(SpotlightOpacity), typeof(double), typeof(CursorEffectsHost),
        new FrameworkPropertyMetadata(0.10d, FrameworkPropertyMetadataOptions.AffectsRender));

    public double SpotlightOpacity
    {
        get => (double)GetValue(SpotlightOpacityProperty);
        set => SetValue(SpotlightOpacityProperty, value);
    }

    public static readonly DependencyProperty EnableParallaxProperty = DependencyProperty.Register(
        nameof(EnableParallax), typeof(bool), typeof(CursorEffectsHost), new PropertyMetadata(true));

    /// <summary>指针响应背景：整体背景光随指针做视差偏移。</summary>
    public bool EnableParallax
    {
        get => (bool)GetValue(EnableParallaxProperty);
        set => SetValue(EnableParallaxProperty, value);
    }

    public static readonly DependencyProperty EnableSpotlightProperty = DependencyProperty.Register(
        nameof(EnableSpotlight), typeof(bool), typeof(CursorEffectsHost), new PropertyMetadata(true));

    public bool EnableSpotlight
    {
        get => (bool)GetValue(EnableSpotlightProperty);
        set => SetValue(EnableSpotlightProperty, value);
    }

    public static readonly DependencyProperty EnableTrailProperty = DependencyProperty.Register(
        nameof(EnableTrail), typeof(bool), typeof(CursorEffectsHost), new PropertyMetadata(true));

    public bool EnableTrail
    {
        get => (bool)GetValue(EnableTrailProperty);
        set => SetValue(EnableTrailProperty, value);
    }

    public static readonly DependencyProperty EnableCursorRingProperty = DependencyProperty.Register(
        nameof(EnableCursorRing), typeof(bool), typeof(CursorEffectsHost), new PropertyMetadata(true));

    /// <summary>自定义光标：弹性跟随的光环 + 精确跟随的圆点。</summary>
    public bool EnableCursorRing
    {
        get => (bool)GetValue(EnableCursorRingProperty);
        set => SetValue(EnableCursorRingProperty, value);
    }

    #endregion

    private const int TrailCapacity = 9;
    private const double TrailLifeMs = 260d;

    private readonly List<(Point Point, long Tick)> _trail = new(TrailCapacity);
    private readonly SolidColorBrush _trailBrush;
    private readonly SolidColorBrush _cursorBrush;
    private readonly Pen _ringPen;
    private readonly RadialGradientBrush _spotlightBrush;
    private readonly RadialGradientBrush _parallaxBrush;

    private Point _target;
    private Point _spot;
    private Point _ring;
    private bool _inited;
    private bool _hooked;
    private bool _pointerInside;
    private double _presence;

    public CursorEffectsHost()
    {
        IsHitTestVisible = false;
        Focusable = false;
        ClipToBounds = false;

        _trailBrush = new SolidColorBrush(Color.FromArgb(0x55, 0x13, 0x70, 0xF3));
        _cursorBrush = new SolidColorBrush(Color.FromArgb(0xCC, 0x13, 0x70, 0xF3));
        _ringPen = new Pen(new SolidColorBrush(Color.FromArgb(0x88, 0x13, 0x70, 0xF3)), 1.4d);

        _spotlightBrush = new RadialGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            RadiusX = 260d,
            RadiusY = 260d
        };
        _spotlightBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x22, 0x13, 0x70, 0xF3), 0d));
        _spotlightBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x0B, 0x13, 0x70, 0xF3), 0.55d));
        _spotlightBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0x13, 0x70, 0xF3), 1d));

        _parallaxBrush = new RadialGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            RadiusX = 420d,
            RadiusY = 420d
        };
        _parallaxBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x10, 0x13, 0x70, 0xF3), 0d));
        _parallaxBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0x13, 0x70, 0xF3), 1d));

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_hooked)
            return;
        _hooked = true;
        CompositionTarget.Rendering += OnRendering;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (!_hooked)
            return;
        _hooked = false;
        CompositionTarget.Rendering -= OnRendering;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        if (!ModMotion.IsEnabled)
        {
            if (_presence > 0d)
            {
                _presence = 0d;
                InvalidateVisual();
            }

            return;
        }

        // 仅在指针位于本窗口内时激活
        var window = Window.GetWindow(this);
        if (window is null)
            return;
        var position = Mouse.GetPosition(this);
        var inside = IsMouseOver || (position.X >= 0d && position.Y >= 0d &&
                                     position.X <= ActualWidth && position.Y <= ActualHeight);
        if (inside != _pointerInside)
        {
            _pointerInside = inside;
            if (!inside && _trail.Count > 0)
                _trail.Clear();
        }

        var targetPresence = inside ? 1d : 0d;
        _presence += (targetPresence - _presence) * 0.18d;
        if (_presence < 0.01d && targetPresence == 0d)
        {
            if (_inited)
            {
                _inited = false;
                InvalidateVisual();
            }

            return;
        }

        if (inside)
        {
            _target = position;
            if (!_inited)
            {
                _spot = _ring = _target;
                _inited = true;
            }

            if (EnableTrail)
            {
                var now = Environment.TickCount64;
                if (_trail.Count == 0 || (_trail[0].Point - _target).Length > 1.2d)
                {
                    _trail.Insert(0, (_target, now));
                    while (_trail.Count > TrailCapacity)
                        _trail.RemoveAt(_trail.Count - 1);
                }

                // 指针停住时旧的拖尾点必须自己淡掉，否则会定格在屏幕上
                for (var i = _trail.Count - 1; i >= 0; i--)
                    if (now - _trail[i].Tick > TrailLifeMs)
                        _trail.RemoveAt(i);
            }
            else if (_trail.Count > 0)
            {
                _trail.Clear();
            }
        }

        // 弹性跟随
        _spot += (_target - _spot) * 0.32d;
        _ring += (_target - _ring) * 0.22d;

        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_presence <= 0.01d || ActualWidth <= 0d || ActualHeight <= 0d)
            return;

        var tint = Tint;
        _trailBrush.Color = Color.FromArgb((byte)(0x50 * _presence), tint.R, tint.G, tint.B);
        _cursorBrush.Color = Color.FromArgb((byte)(0x70 * _presence), tint.R, tint.G, tint.B);
        ((SolidColorBrush)_ringPen.Brush).Color = Color.FromArgb((byte)(0x8C * _presence), tint.R, tint.G, tint.B);

        // 1. 指针响应背景（大范围、极淡，带视差）
        if (EnableParallax)
        {
            var px = ActualWidth / 2d + (_spot.X - ActualWidth / 2d) * 0.55d;
            var py = ActualHeight / 2d + (_spot.Y - ActualHeight / 2d) * 0.55d;
            _parallaxBrush.Center = new Point(px, py);
            _parallaxBrush.GradientOrigin = new Point(px, py);
            dc.DrawRectangle(_parallaxBrush, null, new Rect(0d, 0d, ActualWidth, ActualHeight));
        }

        // 2. 光标聚光灯
        if (EnableSpotlight)
        {
            var radius = SpotlightRadius;
            _spotlightBrush.RadiusX = radius;
            _spotlightBrush.RadiusY = radius;
            _spotlightBrush.Center = _spot;
            _spotlightBrush.GradientOrigin = _spot;
            ((GradientStop)_spotlightBrush.GradientStops[0]).Color =
                Color.FromArgb((byte)(0x24 * SpotlightOpacity / 0.10d * _presence), tint.R, tint.G, tint.B);
            dc.DrawRectangle(_spotlightBrush, null, new Rect(0d, 0d, ActualWidth, ActualHeight));
        }

        // 3. 光标拖尾：由近及远逐渐缩小、变淡，并按存活时间衰减
        if (EnableTrail && _trail.Count > 1)
        {
            var now = Environment.TickCount64;
            for (var i = 1; i < _trail.Count; i++)
            {
                var age = (now - _trail[i].Tick) / TrailLifeMs;
                if (age >= 1d)
                    continue;
                var ratio = (1d - age) * (1d - i / (double)_trail.Count);
                var size = 3.4d * ratio * _presence;
                if (size < 0.4d)
                    continue;
                var alpha = (byte)(0x40 * ratio * ratio * _presence);
                _trailBrush.Color = Color.FromArgb(alpha, tint.R, tint.G, tint.B);
                dc.DrawEllipse(_trailBrush, null, _trail[i].Point, size, size);
            }
        }

        // 4. 自定义光标：弹性光环
        if (EnableCursorRing)
        {
            var ringRadius = 9d + (1d - _presence) * 6d;
            dc.DrawEllipse(null, _ringPen, _ring, ringRadius, ringRadius);
            // 5. 自定义光标：精确圆点。做得很小很淡，避免和系统指针叠成"双光标"
            dc.DrawEllipse(_cursorBrush, null, _target, 1.6d * _presence, 1.6d * _presence);
        }
    }
}
