using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace PCL;

/// <summary>
///     轻量轮播容器。把子元素按顺序横向排列，通过平移切换，底部有胶囊指示器，支持自动播放与手动切换。
///     XAML 中直接把每个页面作为子元素填入即可。
/// </summary>
public class MyCarousel : Grid
{
    private readonly Grid _root;
    private readonly Border _viewport;
    private readonly StackPanel _strip;
    private readonly StackPanel _dots;
    private readonly DispatcherTimer _timer;
    private readonly List<UIElement> _items = new();
    private readonly List<Border> _dotItems = new();
    private readonly TranslateTransform _translate = new(0d, 0d);

    private bool _collected;
    private int _index;

    public MyCarousel()
    {
        ClipToBounds = true;

        _root = new Grid();
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1d, GridUnitType.Star) });
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        _strip = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            RenderTransform = _translate
        };

        _viewport = new Border
        {
            ClipToBounds = true,
            Child = _strip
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

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5d) };
        _timer.Tick += (_, _) => Move(_index + 1);

        Loaded += OnLoaded;
        Unloaded += (_, _) => _timer.Stop();
        SizeChanged += (_, _) => ApplyItemWidth();
        MouseEnter += (_, _) => _timer.Stop();
        MouseLeave += (_, _) =>
        {
            if (AutoPlay)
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
        foreach (var item in _strip.Children.OfType<FrameworkElement>())
            item.Width = width;
        _translate.X = -_index * width;
    }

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
        UpdateDots();
        if (AutoPlay)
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
            var width = _viewport.ActualWidth > 0d ? _viewport.ActualWidth : ActualWidth;
            _translate.X = -normalized * width;
        }

        UpdateDots();
    }

    private void AnimateTo(int index)
    {
        var width = _viewport.ActualWidth > 0d ? _viewport.ActualWidth : ActualWidth;
        if (width <= 0d)
            return;
        var target = -index * width;
        var delta = target - _translate.X;
        if (Math.Abs(delta) < 0.5d)
            return;
        ModAnimation.AniStart(
            ModAnimation.AaTranslateX(_strip, delta, ModMotion.Slow + 80, 0, ModMotion.EaseInOut),
            "carousel-" + GetHashCode());
    }

    private void UpdateDots()
    {
        for (var i = 0; i < _dotItems.Count; i++)
        {
            var active = i == _index;
            var dot = _dotItems[i];
            var targetWidth = active ? 16d : 6d;
            var targetColor = active
                ? Color.FromRgb(0x13, 0x70, 0xF3)
                : Color.FromArgb(0x40, 0x80, 0x80, 0x80);

            if (dot.Background is SolidColorBrush brush && brush.IsFrozen is false)
                brush.Color = targetColor;
            else
                dot.Background = new SolidColorBrush(targetColor);

            ModAnimation.AniStart(
                ModAnimation.AaWidth(dot, targetWidth - dot.Width, ModMotion.Base, 0, ModMotion.EaseOut),
                "dot-" + dot.GetHashCode());
            dot.CornerRadius = new CornerRadius(3d);
        }
    }
}
