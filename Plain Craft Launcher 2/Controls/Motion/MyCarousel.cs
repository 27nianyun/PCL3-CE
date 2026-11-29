using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace PCL;

/// <summary>
///     轻量轮播容器。把子元素按顺序横向排列，通过平移切换，底部有胶囊指示器，支持自动播放、鼠标拖动与手动切换。
///     XAML 中直接把每个页面作为子元素填入即可。
/// </summary>
public class MyCarousel : Grid
{
    // 拖动参数：超过阈值才认定是拖动，否则保留给子元素当普通点击
    private const double DragThreshold = 5d;
    private const double RubberBand = 0.32d;
    private const double FlickVelocity = 0.42d; // px/ms，超过即视为轻甩
    private const double SettleRatio = 0.28d; // 甩过半页才翻页，否则回弹

    private readonly Grid _root;
    private readonly Border _viewport;
    private readonly Canvas _stage;
    private readonly StackPanel _strip;
    private readonly StackPanel _dots;
    private readonly DispatcherTimer _timer;
    private readonly List<UIElement> _items = new();
    private readonly List<Border> _dotItems = new();
    private readonly TranslateTransform _translate = new(0d, 0d);
    private readonly string _group;

    private bool _collected;
    private bool _hovered;
    private bool _pressing;
    private bool _dragging;
    private int _index;
    private int _lastNearest = -1;
    private Point _pressPoint;
    private double _pressOffset;
    private double _lastMoveX;
    private long _lastMoveTick;
    private double _velocity;

    public MyCarousel()
    {
        ClipToBounds = true;

        _group = "carousel-" + GetHashCode();

        _root = new Grid();
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1d, GridUnitType.Star) });
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        _strip = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            RenderTransform = _translate
        };

        // 横向条带放进 Canvas：Canvas 不参与父级测量，否则 N 张卡的宽度会把整页撑宽
        _stage = new Canvas { ClipToBounds = true };
        _stage.Children.Add(_strip);

        _viewport = new Border
        {
            ClipToBounds = true,
            Child = _stage
        };
        _root.Children.Add(_viewport);

        _dots = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0d, 8d, 0d, 0d)
        };
        Grid.SetRow(_dots, 1);
        _root.Children.Add(_dots);

        Children.Add(_root);

        // 拖动：按下先不动手，横向位移超过阈值才接管鼠标，避免把卡片内的点击吞掉
        _viewport.Cursor = Cursors.Hand;
        _viewport.PreviewMouseLeftButtonDown += OnDragStart;
        _viewport.PreviewMouseMove += OnDragMove;
        _viewport.PreviewMouseLeftButtonUp += OnDragEnd;
        _viewport.LostMouseCapture += OnLostCapture;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5d) };
        _timer.Tick += (_, _) =>
        {
            // 拖动过程中不要被自动播放打断
            if (_pressing || _dragging)
                return;
            Move(_index + 1);
        };

        Loaded += OnLoaded;
        Unloaded += (_, _) => _timer.Stop();
        SizeChanged += (_, _) => ApplyItemWidth();
        MouseEnter += (_, _) =>
        {
            // 指针停在轮播上时不自动切换，避免刚看完就被翻走
            _hovered = true;
            _timer.Stop();
        };
        MouseLeave += (_, _) =>
        {
            _hovered = false;
            if (AutoPlay && !_pressing)
                _timer.Start();
        };
    }

    #region 属性

    public static readonly DependencyProperty AutoPlayProperty = DependencyProperty.Register(
        nameof(AutoPlay), typeof(bool), typeof(MyCarousel), new PropertyMetadata(true, OnAutoPlayChanged));

    public bool AutoPlay
    {
        get => (bool)GetValue(AutoPlayProperty);
        set => SetValue(AutoPlayProperty, value);
    }

    public static readonly DependencyProperty IndexProperty = DependencyProperty.Register(
        nameof(Index), typeof(int), typeof(MyCarousel), new PropertyMetadata(0, OnIndexChanged));

    public int Index
    {
        get => (int)GetValue(IndexProperty);
        set => SetValue(IndexProperty, value);
    }

    #endregion

    private static void OnAutoPlayChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not MyCarousel carousel)
            return;
        if (e.NewValue is true)
            carousel._timer.Start();
        else
            carousel._timer.Stop();
    }

    private static void OnIndexChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not MyCarousel carousel || !carousel._collected)
            return;
        var target = e.NewValue is int value ? value : 0;
        if (target == carousel._index)
            return;
        carousel.Normalize(target, true);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_collected)
        {
            _collected = true;
            // 把 XAML 中声明的子元素搬到横向条带上
            var pending = Children.OfType<UIElement>().Where(child => !ReferenceEquals(child, _root)).ToList();
            foreach (var child in pending)
            {
                Children.Remove(child);
                _items.Add(child);
                _strip.Children.Add(child);
            }

            BuildDots();
        }

        ApplyItemWidth();
        Normalize(Index, false);
        if (AutoPlay && _items.Count > 1)
            _timer.Start();
    }

    private void BuildDots()
    {
        _dots.Children.Clear();
        _dotItems.Clear();
        if (_items.Count <= 1)
            return;

        for (var i = 0; i < _items.Count; i++)
        {
            var dot = new Border
            {
                Width = 6d,
                Height = 6d,
                CornerRadius = new CornerRadius(3d),
                Margin = new Thickness(3d, 0d, 3d, 0d),
                Background = new SolidColorBrush(Color.FromArgb(0x40, 0x80, 0x80, 0x80)),
                Cursor = Cursors.Hand
            };
            var target = i;
            dot.MouseLeftButtonDown += (_, args) =>
            {
                args.Handled = true;
                Move(target);
            };
            _dotItems.Add(dot);
            _dots.Children.Add(dot);
        }
    }

    private void ApplyItemWidth()
    {
        var width = _viewport.ActualWidth;
        if (width <= 0d)
            width = ActualWidth;
        if (width <= 0d)
            return;

        // Canvas 不会拉伸子元素，条带尺寸需要手动对齐视口
        var height = _viewport.ActualHeight;
        if (height > 0d)
            _strip.Height = height;
        foreach (var item in _strip.Children.OfType<FrameworkElement>())
            item.Width = width;
        if (!_dragging)
            _translate.X = -_index * width;
    }

    #region 拖动

    private double ViewportWidth
    {
        get
        {
            var width = _viewport.ActualWidth;
            return width > 0d ? width : ActualWidth;
        }
    }

    private void OnDragStart(object sender, MouseButtonEventArgs e)
    {
        if (_items.Count <= 1 || e.ChangedButton != MouseButton.Left)
            return;
        // 只记录起点，不抢捕获，让卡片内的按钮仍然能正常响应点击
        _pressing = true;
        _dragging = false;
        _lastNearest = -1;
        _velocity = 0d;
        _pressPoint = e.GetPosition(this);
        _pressOffset = _translate.X;
        _lastMoveX = _pressPoint.X;
        _lastMoveTick = Environment.TickCount64;
        _timer.Stop();
    }

    private void OnDragMove(object sender, MouseEventArgs e)
    {
        if (!_pressing)
            return;

        var x = e.GetPosition(this).X;
        var dx = x - _pressPoint.X;
        if (!_dragging)
        {
            if (Math.Abs(dx) < DragThreshold)
                return;
            _dragging = true;
            // 越过阈值才接管鼠标，松手时卡片内的 MouseLeftButtonUp 也就不会误触发
            ModAnimation.AniStop(_group);
            StopCardFeedback();
            _viewport.CaptureMouse();
        }

        e.Handled = true;

        var width = ViewportWidth;
        if (width <= 0d)
            return;

        var offset = _pressOffset + dx;
        var min = -(_items.Count - 1) * width;
        if (offset > 0d)
            offset *= RubberBand; // 到头继续拖：阻尼，拖不动但有跟手感
        else if (offset < min)
            offset = min + (offset - min) * RubberBand;

        _translate.X = offset;
        ApplyDragFeedback(-offset / width);

        var tick = Environment.TickCount64;
        var elapsed = tick - _lastMoveTick;
        if (elapsed > 0)
        {
            var instant = (x - _lastMoveX) / elapsed;
            _velocity = _velocity * 0.55d + instant * 0.45d; // 平滑，避免最后一帧抖动带偏方向
            _lastMoveTick = tick;
            _lastMoveX = x;
        }

        var nearest = (int)Math.Round(-offset / width);
        nearest = Math.Max(0, Math.Min(_items.Count - 1, nearest));
        if (nearest != _lastNearest)
        {
            _lastNearest = nearest;
            UpdateDots(nearest, false);
        }
    }

    private void OnDragEnd(object sender, MouseButtonEventArgs e)
    {
        if (!_pressing)
            return;

        var dragged = _dragging;
        _pressing = false;

        if (!dragged)
        {
            // 只是点了一下，交给卡片自己的点击逻辑，并恢复自动播放
            if (AutoPlay && !_hovered)
            {
                _timer.Stop();
                _timer.Start();
            }

            return;
        }

        _dragging = false;
        if (_viewport.IsMouseCaptured)
            _viewport.ReleaseMouseCapture();

        ResetDragFeedback();

        var width = ViewportWidth;
        if (width <= 0d)
            return;

        var pages = -_translate.X / width;
        var idle = Environment.TickCount64 - _lastMoveTick;
        // 停手超过 110ms 就不算甩，避免放慢后松手还继续翻页
        var velocity = idle > 110 ? 0d : _velocity;

        var target = _index;
        if (Math.Abs(velocity) > FlickVelocity)
            target = _index + (velocity < 0d ? 1 : -1); // 左甩看下一页、右甩看上一页
        else if (pages - _index > SettleRatio)
            target = _index + 1;
        else if (pages - _index < -SettleRatio)
            target = _index - 1;

        Settle(Math.Max(0, Math.Min(_items.Count - 1, target)));
    }

    private void OnLostCapture(object sender, MouseEventArgs e)
    {
        if (!_dragging)
            return;
        // 捕获被别处抢走（切窗口等）时把位置收回最近的页，别停在半路
        var width = ViewportWidth;
        if (width <= 0d)
            return;
        _dragging = false;
        _pressing = false;
        ResetDragFeedback();
        var nearest = (int)Math.Round(-_translate.X / width);
        Settle(Math.Max(0, Math.Min(_items.Count - 1, nearest)));
    }

    #region 卡片跟随

    /// <summary>
    ///     拖动时让每张卡片按它离视口的距离做缩放与淡出：正中的卡片稍微抬起，被拖走的卡片缩小后退，
    ///     这样条带平移时卡片不会像一整块板子，而是各自有前后层次。
    /// </summary>
    /// <param name="progress">当前视口落在第几页（浮点，可为负或超出范围）。</param>
    private void ApplyDragFeedback(double progress)
    {
        // 刚过拖动阈值时几乎不生效，拖出四分之一页后才完全进入状态，避免一动就跳
        var amount = Math.Clamp(Math.Abs(progress - _index) * 4d, 0d, 1d);

        for (var i = 0; i < _items.Count; i++)
        {
            if (_items[i] is not FrameworkElement item)
                continue;

            var t = Math.Clamp(Math.Abs(i - progress), 0d, 1d); // 0 = 正对视口，1 = 完全在隔壁
            item.RenderTransformOrigin = new Point(0.5d, 0.5d);

            var scale = EnsureScale(item);
            var targetScale = 1d + (0.012d - 0.027d * t) * amount;
            if (Math.Abs(scale.ScaleX - targetScale) > 0.0004d)
            {
                scale.ScaleX = targetScale;
                scale.ScaleY = targetScale;
            }

            var targetOpacity = 1d - 0.14d * t * amount;
            if (Math.Abs(item.Opacity - targetOpacity) > 0.003d)
                item.Opacity = targetOpacity;
        }
    }

    /// <summary>松手后把卡片的缩放与透明度平滑收回原样。</summary>
    private void ResetDragFeedback()
    {
        foreach (var item in _items.OfType<FrameworkElement>())
        {
            var scale = FindScale(item);
            if (scale is not null && Math.Abs(scale.ScaleX - 1d) > 0.0004d)
            {
                var delta = 1d - scale.ScaleX;
                ModAnimation.AniStart(
                    new List<ModAnimation.AniData>
                    {
                        ModAnimation.AaDouble(scale, ScaleTransform.ScaleXProperty, delta, ModMotion.Base, 0,
                            ModMotion.EaseOut),
                        ModAnimation.AaDouble(scale, ScaleTransform.ScaleYProperty, delta, ModMotion.Base, 0,
                            ModMotion.EaseOut)
                    }, "carousel-card-" + item.GetHashCode());
            }

            if (Math.Abs(item.Opacity - 1d) > 0.003d)
                ModAnimation.AniStart(
                    ModAnimation.AaOpacity(item, 1d - item.Opacity, ModMotion.Base, 0, ModMotion.EaseOut),
                    "carousel-card-o-" + item.GetHashCode());
        }
    }

    /// <summary>打断上一次松手后的回位动画，避免连续拖动时两套数值互相打架。</summary>
    private void StopCardFeedback()
    {
        foreach (var item in _items.OfType<FrameworkElement>())
        {
            ModAnimation.AniStop("carousel-card-" + item.GetHashCode());
            ModAnimation.AniStop("carousel-card-o-" + item.GetHashCode());
        }
    }

    private static ScaleTransform? FindScale(UIElement element)
    {
        return element.RenderTransform switch
        {
            ScaleTransform scale => scale,
            TransformGroup group => group.Children.OfType<ScaleTransform>().FirstOrDefault(),
            _ => null
        };
    }

    private static ScaleTransform EnsureScale(UIElement element)
    {
        var existing = FindScale(element);
        if (existing is not null)
            return existing;

        var created = new ScaleTransform(1d, 1d);
        switch (element.RenderTransform)
        {
            case null:
                element.RenderTransform = created;
                break;
            case TransformGroup group:
                group.Children.Add(created);
                break;
            default:
                // 保留卡片原有的变换，缩放到外面再套一层
                var wrapper = new TransformGroup();
                wrapper.Children.Add(element.RenderTransform);
                wrapper.Children.Add(created);
                element.RenderTransform = wrapper;
                break;
        }

        return created;
    }

    #endregion

    /// <summary>松手后归位：把当前位置对齐到 target 页。</summary>
    private void Settle(int target)
    {
        var moved = target != _index;
        _index = target;
        Index = target;
        UpdateDots(target);
        AnimateTo(target, moved ? ModMotion.Base + 40 : ModMotion.Fast + 60, ModMotion.EaseOut);
        if (AutoPlay && !_hovered)
        {
            _timer.Stop();
            _timer.Start();
        }
    }

    #endregion

    /// <summary>切换到下一页（循环）。</summary>
    public void Next() => Move(_index + 1);

    /// <summary>切换到上一页（循环）。</summary>
    public void Previous() => Move(_index - 1);

    /// <summary>切换到指定页。</summary>
    public void Move(int index)
    {
        if (_items.Count == 0)
            return;
        var normalized = (index % _items.Count + _items.Count) % _items.Count;
        if (normalized == _index)
            return;
        _index = normalized;
        Index = normalized;
        AnimateTo(normalized);
        UpdateDots(normalized);
        if (AutoPlay && !_hovered)
        {
            _timer.Stop();
            _timer.Start();
        }
    }

    private void Normalize(int index, bool animate)
    {
        if (_items.Count == 0)
            return;
        var normalized = (index % _items.Count + _items.Count) % _items.Count;
        _index = normalized;
        if (animate)
            AnimateTo(normalized);
        else
        {
            var width = ViewportWidth;
            _translate.X = -normalized * width;
        }

        UpdateDots(normalized);
    }

    private void AnimateTo(int index, int duration = ModMotion.Slow + 80, ModAnimation.AniEase? ease = null)
    {
        var width = ViewportWidth;
        if (width <= 0d)
            return;
        var target = -index * width;
        var delta = target - _translate.X;
        if (Math.Abs(delta) < 0.5d)
            return;
        ModAnimation.AniStart(
            ModAnimation.AaTranslateX(_strip, delta, duration, 0, ease ?? ModMotion.EaseInOut), _group);
    }

    private void UpdateDots(int active, bool animate = true)
    {
        for (var i = 0; i < _dotItems.Count; i++)
        {
            var isActive = i == active;
            var dot = _dotItems[i];
            var targetWidth = isActive ? 16d : 6d;
            var targetColor = isActive
                ? Color.FromRgb(0x13, 0x70, 0xF3)
                : Color.FromArgb(0x40, 0x80, 0x80, 0x80);

            if (dot.Background is SolidColorBrush brush && brush.IsFrozen is false)
                brush.Color = targetColor;
            else
                dot.Background = new SolidColorBrush(targetColor);

            var key = "dot-" + dot.GetHashCode();
            ModAnimation.AniStop(key);
            if (animate)
                ModAnimation.AniStart(
                    ModAnimation.AaWidth(dot, targetWidth - dot.Width, ModMotion.Base, 0, ModMotion.EaseOut), key);
            else
                dot.Width = targetWidth;
            dot.CornerRadius = new CornerRadius(3d);
        }
    }
}
