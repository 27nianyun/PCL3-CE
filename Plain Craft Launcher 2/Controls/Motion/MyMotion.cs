using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace PCL;

/// <summary>
///     元素级动效附加属性。全部以 <c>local:MyMotion.XXX</c> 的形式在 XAML 中声明，不改动原有控件样式。
/// </summary>
public static class MyMotion
{
    #region 通用工具

    /// <summary>找到可以承载临时视觉元素的面板。</summary>
    private static Panel? FindPanel(DependencyObject? element)
    {
        while (element is not null)
        {
            switch (element)
            {
                case Panel panel:
                    return panel;
                case Border { Child: Panel childPanel }:
                    return childPanel;
                case ContentControl { Content: Panel contentPanel }:
                    return contentPanel;
                case Decorator { Child: Panel decoratorPanel }:
                    return decoratorPanel;
            }

            element = VisualTreeHelper.GetParent(element);
        }

        return null;
    }

    private static T? FindChild<T>(DependencyObject? parent, string tag) where T : FrameworkElement
    {
        if (parent is null)
            return null;
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed && Equals(typed.Tag, tag))
                return typed;
            var nested = FindChild<T>(child, tag);
            if (nested is not null)
                return nested;
        }

        return null;
    }

    private static TranslateTransform EnsureTranslate(FrameworkElement element)
    {
        switch (element.RenderTransform)
        {
            case TranslateTransform translate:
                return translate;
            case TransformGroup group:
            {
                foreach (var child in group.Children)
                    if (child is TranslateTransform existing)
                        return existing;
                var added = new TranslateTransform(0d, 0d);
                group.Children.Insert(0, added);
                return added;
            }
            default:
            {
                var created = new TranslateTransform(0d, 0d);
                if (element.RenderTransform is null)
                {
                    element.RenderTransform = created;
                }
                else
                {
                    // 保留已有变换，不能直接顶掉
                    var wrapped = new TransformGroup();
                    wrapped.Children.Add(element.RenderTransform);
                    wrapped.Children.Add(created);
                    element.RenderTransform = wrapped;
                }

                return created;
            }
        }
    }

    /// <summary>取（或创建）元素上的斜切变换，用于模拟卡片随指针转动。</summary>
    private static SkewTransform EnsureSkew(FrameworkElement element)
    {
        switch (element.RenderTransform)
        {
            case SkewTransform skew:
                return skew;
            case TransformGroup group:
            {
                foreach (var child in group.Children)
                    if (child is SkewTransform existing)
                        return existing;
                var added = new SkewTransform();
                group.Children.Add(added);
                return added;
            }
            default:
            {
                var created = new SkewTransform();
                var wrapped = new TransformGroup();
                if (element.RenderTransform is not null)
                    wrapped.Children.Add(element.RenderTransform);
                wrapped.Children.Add(created);
                element.RenderTransform = wrapped;
                return created;
            }
        }
    }

    #endregion

    #region 点击涟漪

    public static readonly DependencyProperty RippleProperty = DependencyProperty.RegisterAttached(
        "Ripple", typeof(bool), typeof(MyMotion), new PropertyMetadata(false, OnRippleChanged));

    public static bool GetRipple(DependencyObject element) => (bool)element.GetValue(RippleProperty);
    public static void SetRipple(DependencyObject element, bool value) => element.SetValue(RippleProperty, value);

    private static readonly DependencyProperty RippleHookedProperty = DependencyProperty.RegisterAttached(
        "RippleHooked", typeof(bool), typeof(MyMotion), new PropertyMetadata(false));

    private static void OnRippleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element || e.NewValue is not true)
            return;
        if ((bool)element.GetValue(RippleHookedProperty))
            return;
        element.SetValue(RippleHookedProperty, true);
        element.PreviewMouseLeftButtonDown += RippleOnMouseDown;
    }

    private static void RippleOnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement host || !ModMotion.IsEnabled)
            return;

        // 用 Adorner 承载涟漪，天然裁剪在控件边界内，且不干扰原控件的命中测试
        var layer = AdornerLayer.GetAdornerLayer(host);
        if (layer is null)
            return;

        var tint = TryFindTint(host);
        var adorner = new RippleAdorner(host, e.GetPosition(host), tint);
        layer.Add(adorner);
        adorner.Play(() => layer.Remove(adorner));
    }

    private static Color TryFindTint(FrameworkElement host)
    {
        var resource = host.TryFindResource("ColorObject3");
        return resource is Color color ? color : Color.FromRgb(0x13, 0x70, 0xF3);
    }

    #endregion

    #region 倾斜卡片 / 跟随鼠标转动

    public static readonly DependencyProperty TiltProperty = DependencyProperty.RegisterAttached(
        "Tilt", typeof(double), typeof(MyMotion), new PropertyMetadata(0d, OnTiltChanged));

    /// <summary>倾斜强度，1 为默认强度，0 表示关闭。</summary>
    public static double GetTilt(DependencyObject element) => (double)element.GetValue(TiltProperty);
    public static void SetTilt(DependencyObject element, double value) => element.SetValue(TiltProperty, value);

    private const string TiltGlowTag = "PCL.TiltGlow";

    private static void OnTiltChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element)
            return;
        if (e.OldValue is double oldValue && oldValue > 0d)
        {
            element.MouseMove -= TiltOnMouseMove;
            element.MouseLeave -= TiltOnMouseLeave;
        }

        if (e.NewValue is double value && value > 0d)
        {
            element.MouseMove += TiltOnMouseMove;
            element.MouseLeave += TiltOnMouseLeave;
        }
    }

    private static void TiltOnMouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement host)
            return;
        var strength = GetTilt(host);
        if (strength <= 0d || !ModMotion.IsEnabled)
            return;

        var width = host.ActualWidth;
        var height = host.ActualHeight;
        if (width <= 0d || height <= 0d)
            return;

        var position = e.GetPosition(host);
        var ratioX = position.X / width - 0.5d;
        var ratioY = position.Y / height - 0.5d;

        // 高光跟随：在光标位置点亮一块柔和的径向光
        var glow = FindChild<Border>(host, TiltGlowTag) ?? CreateTiltGlow(host);
        if (glow?.Background is RadialGradientBrush brush)
        {
            var center = new Point(position.X, position.Y);
            brush.Center = center;
            brush.GradientOrigin = center;
        }

        // 轻微斜切 + 水平微移，读起来像卡片被指针"带着转"
        var skew = EnsureSkew(host);
        var maxAngle = 2.2d * strength;
        skew.CenterX = width / 2d;
        skew.CenterY = height / 2d;
        skew.AngleX = -ratioY * maxAngle;
        skew.AngleY = ratioX * maxAngle * 0.35d;

        var translate = EnsureTranslate(host);
        translate.X = -ratioX * 2.2d * strength;
    }

    private static Border CreateTiltGlow(FrameworkElement host)
    {
        var glow = new Border
        {
            Tag = TiltGlowTag,
            IsHitTestVisible = false,
            Background = new RadialGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute,
                RadiusX = 160d,
                RadiusY = 160d,
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF), 0d),
                    new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1d)
                }
            },
            Opacity = 0d
        };

        if (host is Panel panel)
        {
            Panel.SetZIndex(glow, 90);
            panel.Children.Add(glow);
        }
        else if (host is Border border && border.Child is Panel childPanel)
        {
            Panel.SetZIndex(glow, 90);
            childPanel.Children.Add(glow);
        }
        else
        {
            return null!;
        }

        ModAnimation.AniStart(ModAnimation.AaOpacity(glow, 1d, ModMotion.Base, 0, ModMotion.EaseOut));
        return glow;
    }

    private static void TiltOnMouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement host)
            return;

        // 水平位移与斜切归零（不动 Y，避免和悬停上浮打架）
        var translate = EnsureTranslate(host);
        var skew = EnsureSkew(host);
        if (Math.Abs(translate.X) > 0.01d || Math.Abs(skew.AngleX) > 0.01d || Math.Abs(skew.AngleY) > 0.01d)
            ModAnimation.AniStart(new List<ModAnimation.AniData>
            {
                ModAnimation.AaTranslateX(host, -translate.X, ModMotion.Slow, 0, ModMotion.EaseOut),
                ModAnimation.AaDouble(skew, SkewTransform.AngleXProperty, -skew.AngleX, ModMotion.Slow, 0,
                    ModMotion.EaseOut),
                ModAnimation.AaDouble(skew, SkewTransform.AngleYProperty, -skew.AngleY, ModMotion.Slow, 0,
                    ModMotion.EaseOut)
            }, "tilt-reset-" + host.GetHashCode());

        // 高光淡出
        var glow = FindChild<Border>(host, TiltGlowTag);
        if (glow is not null)
            ModAnimation.AniStart(new List<ModAnimation.AniData>
            {
                ModAnimation.AaOpacity(glow, -glow.Opacity, ModMotion.Fast, 0, ModMotion.EaseOut),
                ModAnimation.AaCode(() =>
                {
                    if (glow.Parent is Panel parent)
                        parent.Children.Remove(glow);
                }, ModMotion.Fast + 40)
            }, "tilt-glow-" + host.GetHashCode());
    }

    #endregion

    #region 磁吸按钮

    public static readonly DependencyProperty MagneticProperty = DependencyProperty.RegisterAttached(
        "Magnetic", typeof(double), typeof(MyMotion), new PropertyMetadata(0d, OnMagneticChanged));

    /// <summary>磁吸强度（像素），0 表示关闭。</summary>
    public static double GetMagnetic(DependencyObject element) => (double)element.GetValue(MagneticProperty);
    public static void SetMagnetic(DependencyObject element, double value) => element.SetValue(MagneticProperty, value);

    private static void OnMagneticChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element)
            return;
        if (e.OldValue is double oldValue && oldValue > 0d)
        {
            element.MouseMove -= MagneticOnMouseMove;
            element.MouseLeave -= MagneticOnMouseLeave;
        }

        if (e.NewValue is double value && value > 0d)
        {
            element.MouseMove += MagneticOnMouseMove;
            element.MouseLeave += MagneticOnMouseLeave;
        }
    }

    private static void MagneticOnMouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement host)
            return;
        var strength = GetMagnetic(host);
        if (strength <= 0d || !ModMotion.IsEnabled)
            return;
        var width = host.ActualWidth;
        var height = host.ActualHeight;
        if (width <= 0d || height <= 0d)
            return;

        var position = e.GetPosition(host);
        var ratioX = position.X / width - 0.5d;
        var ratioY = position.Y / height - 0.5d;
        var translate = EnsureTranslate(host);
        var targetX = ratioX * strength;
        var targetY = ratioY * strength;
        // 位移变化太小时不重启动画，否则高频 MouseMove 会让动画永远停在起步阶段
        if (Math.Abs(targetX - translate.X) < 0.4d && Math.Abs(targetY - translate.Y) < 0.4d)
            return;
        ModAnimation.AniStart(new List<ModAnimation.AniData>
        {
            ModAnimation.AaTranslateX(host, targetX - translate.X, 90, 0, ModMotion.EaseOut),
            ModAnimation.AaTranslateY(host, targetY - translate.Y, 90, 0, ModMotion.EaseOut)
        }, "magnet-" + host.GetHashCode());
    }

    private static void MagneticOnMouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement host)
            return;
        var translate = EnsureTranslate(host);
        if (Math.Abs(translate.X) < 0.01d && Math.Abs(translate.Y) < 0.01d)
            return;
        ModAnimation.AniStart(new List<ModAnimation.AniData>
        {
            ModAnimation.AaTranslateX(host, -translate.X, ModMotion.Slow, 0, ModMotion.EaseSpring),
            ModAnimation.AaTranslateY(host, -translate.Y, ModMotion.Slow, 0, ModMotion.EaseSpring)
        }, "magnet-" + host.GetHashCode());
    }

    #endregion

    #region 悬停显现

    public static readonly DependencyProperty HoverRevealTargetProperty = DependencyProperty.RegisterAttached(
        "HoverRevealTarget", typeof(UIElement), typeof(MyMotion), new PropertyMetadata(null, OnHoverRevealChanged));

    /// <summary>在容器上声明：指针移入容器时，让目标元素淡入上浮显现。</summary>
    public static UIElement? GetHoverRevealTarget(DependencyObject element) =>
        (UIElement?)element.GetValue(HoverRevealTargetProperty);

    public static void SetHoverRevealTarget(DependencyObject element, UIElement? value) =>
        element.SetValue(HoverRevealTargetProperty, value);

    private static readonly DependencyProperty HoverRevealHookedProperty = DependencyProperty.RegisterAttached(
        "HoverRevealHooked", typeof(bool), typeof(MyMotion), new PropertyMetadata(false));

    private static void OnHoverRevealChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement host || e.NewValue is not UIElement target)
            return;

        if (e.OldValue is UIElement oldTarget)
        {
            oldTarget.Opacity = 1d;
        }

        target.Opacity = 0d;
        var translate = EnsureTranslate((FrameworkElement)target);
        translate.Y = ModMotion.ShiftSmall;

        if ((bool)host.GetValue(HoverRevealHookedProperty))
            return;
        host.SetValue(HoverRevealHookedProperty, true);
        host.MouseEnter += (_, _) => Reveal(target, true);
        host.MouseLeave += (_, _) => Reveal(target, false);
    }

    private static void Reveal(UIElement target, bool show)
    {
        var element = (FrameworkElement)target;
        var translate = EnsureTranslate(element);
        if (show)
        {
            ModAnimation.AniStart(new List<ModAnimation.AniData>
            {
                ModAnimation.AaOpacity(element, 1d - element.Opacity, ModMotion.Base, 0, ModMotion.EaseOut),
                ModAnimation.AaTranslateY(element, -translate.Y, ModMotion.Base, 0, ModMotion.EaseOut)
            }, "reveal-" + element.GetHashCode());
        }
        else
        {
            ModAnimation.AniStart(new List<ModAnimation.AniData>
            {
                ModAnimation.AaOpacity(element, -element.Opacity, ModMotion.Fast, 0, ModMotion.EaseOut),
                ModAnimation.AaTranslateY(element, ModMotion.ShiftSmall - translate.Y, ModMotion.Fast, 0,
                    ModMotion.EaseOut)
            }, "reveal-" + element.GetHashCode());
        }
    }

    #endregion

    #region 悬停上浮

    public static readonly DependencyProperty HoverLiftProperty = DependencyProperty.RegisterAttached(
        "HoverLift", typeof(double), typeof(MyMotion), new PropertyMetadata(0d, OnHoverLiftChanged));

    /// <summary>悬停时向上浮起的距离（像素），0 表示关闭。</summary>
    public static double GetHoverLift(DependencyObject element) => (double)element.GetValue(HoverLiftProperty);
    public static void SetHoverLift(DependencyObject element, double value) => element.SetValue(HoverLiftProperty, value);

    private static void OnHoverLiftChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element)
            return;
        if (e.OldValue is double oldValue && oldValue > 0d)
        {
            element.MouseEnter -= HoverLiftOnEnter;
            element.MouseLeave -= HoverLiftOnLeave;
        }

        if (e.NewValue is double value && value > 0d)
        {
            element.MouseEnter += HoverLiftOnEnter;
            element.MouseLeave += HoverLiftOnLeave;
        }
    }

    private static void HoverLiftOnEnter(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement host)
            return;
        var lift = GetHoverLift(host);
        if (lift <= 0d || !ModMotion.IsEnabled)
            return;
        var translate = EnsureTranslate(host);
        ModAnimation.AniStart(
            ModAnimation.AaTranslateY(host, -lift - translate.Y, ModMotion.Base, 0, ModMotion.EaseOut),
            "lift-" + host.GetHashCode());
    }

    private static void HoverLiftOnLeave(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement host)
            return;
        var translate = EnsureTranslate(host);
        if (Math.Abs(translate.Y) < 0.01d)
            return;
        ModAnimation.AniStart(
            ModAnimation.AaTranslateY(host, -translate.Y, ModMotion.Slow, 0, ModMotion.EaseOut),
            "lift-" + host.GetHashCode());
    }

    #endregion

    #region 图标形变

    public static readonly DependencyProperty IconMorphProperty = DependencyProperty.RegisterAttached(
        "IconMorph", typeof(bool), typeof(MyMotion), new PropertyMetadata(false, OnIconMorphChanged));

    /// <summary>图标切换时做旋转淡入的形变过渡（作用于设置了 Icon 的控件，如 SvgIcon）。</summary>
    public static bool GetIconMorph(DependencyObject element) => (bool)element.GetValue(IconMorphProperty);
    public static void SetIconMorph(DependencyObject element, bool value) => element.SetValue(IconMorphProperty, value);

    private static void OnIconMorphChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element || e.NewValue is not true)
            return;

        var descriptor = System.ComponentModel.TypeDescriptor.GetProperties(element).Find("Icon", false)
                         ?? System.ComponentModel.TypeDescriptor.GetProperties(element).Find("SvgIcon", false);
        if (descriptor is null)
            return;

        descriptor.AddValueChanged(element, (_, _) => MorphIcon(element));
    }

    private static void MorphIcon(FrameworkElement element)
    {
        if (!ModMotion.IsEnabled)
            return;
        element.RenderTransformOrigin = new Point(0.5d, 0.5d);
        element.RenderTransform = new RotateTransform(0d);
        var rotate = (RotateTransform)element.RenderTransform;
        rotate.Angle = -50d;
        element.Opacity = 0.25d;
        ModAnimation.AniStart(new List<ModAnimation.AniData>
        {
            ModAnimation.AaRotateTransform(element, 50d, ModMotion.Slow, 0, ModMotion.EaseSpring),
            ModAnimation.AaOpacity(element, 1d - element.Opacity, ModMotion.Base, 0, ModMotion.EaseOut)
        }, "icon-morph-" + element.GetHashCode());
    }

    #endregion
}

/// <summary>
///     点击涟漪的绘制层。以 Adorner 形式盖在控件上，自动被控件边界裁剪。
/// </summary>
internal sealed class RippleAdorner : Adorner
{
    private readonly Point _origin;
    private readonly Color _tint;
    private readonly SolidColorBrush _brush = new(Color.FromArgb(0x00, 0x00, 0x00, 0x00));
    private double _radius;
    private double _maxRadius = 1d;

    public RippleAdorner(UIElement adorned, Point origin, Color tint) : base(adorned)
    {
        _origin = origin;
        _tint = tint;
        IsHitTestVisible = false;
    }

    public void Play(Action onDone)
    {
        if (AdornedElement is FrameworkElement element)
        {
            var size = element.RenderSize;
            var maxX = Math.Max(_origin.X, size.Width - _origin.X);
            var maxY = Math.Max(_origin.Y, size.Height - _origin.Y);
            _maxRadius = Math.Max(Math.Sqrt(maxX * maxX + maxY * maxY), 1d);
        }

        var duration = ModMotion.Slow + 160;
        ModAnimation.AniStart(new List<ModAnimation.AniData>
        {
            ModAnimation.AaDouble(d =>
            {
                _radius += Convert.ToDouble(d);
                InvalidateVisual();
            }, _maxRadius, duration, 0, ModMotion.EaseOut),
            ModAnimation.AaCode(() => onDone(), duration + 20)
        }, "ripple-" + GetHashCode());
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_radius <= 0.4d)
            return;
        var progress = Math.Clamp(_radius / _maxRadius, 0d, 1d);
        // 扩散初期较明显，后期快速淡出，避免糊住整个控件
        var alpha = (byte)(0x30 * Math.Pow(1d - progress, 1.6d));
        if (alpha == 0)
            return;
        _brush.Color = Color.FromArgb(alpha, _tint.R, _tint.G, _tint.B);
        dc.DrawEllipse(_brush, null, _origin, _radius, _radius);
    }
}
