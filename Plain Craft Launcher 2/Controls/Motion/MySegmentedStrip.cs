using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace PCL;

/// <summary>
///     分段式标签切换条。选中项下方有一枚可滑动的胶囊指示器，文字颜色随选中状态过渡。
///     <para>用法：<c>Labels="概览|统计|设置"</c>，监听 <see cref="SelectionChanged" /> 切换内容。</para>
/// </summary>
public class MySegmentedStrip : Grid
{
    private const double StripHeight = 32d;
    private const double IndicatorInset = 3d;

    private readonly Border _track;
    private readonly Canvas _indicatorLayer;
    private readonly Border _indicator;
    private readonly UniformGrid _labels;
    private readonly List<TextBlock> _texts = new();

    private string[] _items = [];
    private int _selectedIndex;
    private bool _applying;

    public MySegmentedStrip()
    {
        Height = StripHeight;

        _track = new Border { CornerRadius = new CornerRadius(9d) };
        _track.SetResourceReference(BackgroundProperty, "ColorBrushGray7");
        Children.Add(_track);

        _indicatorLayer = new Canvas { IsHitTestVisible = false, ClipToBounds = true };
        Children.Add(_indicatorLayer);

        _indicator = new Border
        {
            Height = StripHeight - IndicatorInset * 2d,
            CornerRadius = new CornerRadius(7d),
            Effect = new DropShadowEffect { BlurRadius = 6d, Opacity = 0.10d, ShadowDepth = 1d, Direction = 270d }
        };
        _indicator.SetResourceReference(BackgroundProperty, "ColorBrushBackground");
        Canvas.SetTop(_indicator, IndicatorInset);
        Canvas.SetLeft(_indicator, IndicatorInset);
        _indicatorLayer.Children.Add(_indicator);

        _labels = new UniformGrid { Columns = 1, VerticalAlignment = VerticalAlignment.Stretch };
        Children.Add(_labels);

        SizeChanged += (_, _) => LayoutIndicator(false);
        Loaded += (_, _) => LayoutIndicator(false);
    }

    #region 属性

    public static readonly DependencyProperty LabelsProperty = DependencyProperty.Register(
        nameof(Labels), typeof(string), typeof(MySegmentedStrip),
        new PropertyMetadata("", OnLabelsChanged));

    /// <summary>标签文字，用竖线分隔，例如 "概览|统计|设置"。</summary>
    public string Labels
    {
        get => (string)GetValue(LabelsProperty);
        set => SetValue(LabelsProperty, value);
    }

    public static readonly DependencyProperty SelectedIndexProperty = DependencyProperty.Register(
        nameof(SelectedIndex), typeof(int), typeof(MySegmentedStrip),
        new FrameworkPropertyMetadata(0,
            FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnSelectedIndexChanged));

    public int SelectedIndex
    {
        get => (int)GetValue(SelectedIndexProperty);
        set => SetValue(SelectedIndexProperty, value);
    }

    public event EventHandler? SelectionChanged;

    #endregion

    private static void OnLabelsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not MySegmentedStrip strip)
            return;
        strip.Rebuild();
    }

    private static void OnSelectedIndexChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not MySegmentedStrip strip)
            return;
        var index = e.NewValue is int value ? value : 0;
        if (index < 0)
            index = 0;
        if (index >= strip._items.Length)
            index = Math.Max(strip._items.Length - 1, 0);
        if (strip._selectedIndex == index && strip._texts.Count > 0)
            return;
        strip._selectedIndex = index;
        strip.LayoutIndicator(true);
        if (!strip._applying)
            strip.SelectionChanged?.Invoke(strip, EventArgs.Empty);
    }

    private void Rebuild()
    {
        _items = string.IsNullOrWhiteSpace(Labels)
            ? []
            : Labels.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        _labels.Children.Clear();
        _texts.Clear();
        _labels.Columns = Math.Max(_items.Length, 1);

        for (var i = 0; i < _items.Length; i++)
        {
            var text = new TextBlock
            {
                Text = _items[i],
                FontSize = 12.5d,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };
            var target = i;
            var hit = new Border
            {
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                Child = text
            };
            hit.MouseLeftButtonDown += (_, args) =>
            {
                args.Handled = true;
                SetCurrentValue(SelectedIndexProperty, target);
            };
            _labels.Children.Add(hit);
            _texts.Add(text);
        }

        LayoutIndicator(false);
    }

    private void LayoutIndicator(bool animate)
    {
        if (_items.Length == 0)
            return;

        var width = ActualWidth;
        if (width <= 0d)
            width = _labels.ActualWidth;
        if (width <= 0d)
            return;

        var segment = width / _items.Length;
        var targetWidth = Math.Max(segment - IndicatorInset * 2d, 4d);
        var targetLeft = segment * _selectedIndex + IndicatorInset;

        // 文字配色
        for (var i = 0; i < _texts.Count; i++)
            _texts[i].SetResourceReference(TextBlock.ForegroundProperty,
                i == _selectedIndex ? "ColorBrush1" : "ColorBrushGray3");

        if (!animate || !ModMotion.IsEnabled)
        {
            _indicator.Width = targetWidth;
            Canvas.SetLeft(_indicator, targetLeft);
            return;
        }

        var currentLeft = Canvas.GetLeft(_indicator);
        if (double.IsNaN(currentLeft))
            currentLeft = targetLeft;
        var leftDelta = targetLeft - currentLeft;
        var widthDelta = targetWidth - _indicator.Width;

        ModAnimation.AniStart(new List<ModAnimation.AniData>
        {
            ModAnimation.AaWidth(_indicator, widthDelta, ModMotion.Slow, 0, ModMotion.EaseOut),
            ModAnimation.AaDouble(_indicator, Canvas.LeftProperty, leftDelta, ModMotion.Slow, 0, ModMotion.EaseInOut)
        }, "segmented-" + GetHashCode());
    }
}
