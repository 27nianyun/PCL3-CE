using System.Collections;
using System.Windows;
using System.Windows.Media;
using PCL.Core.App;

namespace PCL;

/// <summary>
///     全局动效规范与常用动画组合。
///     所有动效都复用 <see cref="ModAnimation" /> 的逐帧引擎，保证与既有交互共用同一套缓动、帧率与速度倍率控制。
/// </summary>
public static partial class ModMotion
{
    #region 规范

    // 时长：整体偏快，符合桌面工具的即时感
    public const int Fast = 130;
    public const int Base = 200;
    public const int Slow = 280;
    public const int Emphasis = 340;

    // 位移：短距离为主，避免大范围跳动
    public const double ShiftSmall = 5d;
    public const double ShiftBase = 9d;
    public const double ShiftLarge = 16d;

    // 缩放：克制，只在 0.94 ~ 1.03 之间
    public const double ScaleIn = 0.94d;
    public const double ScalePress = 0.97d;
    public const double ScaleHover = 1.02d;

    /// <summary>
    ///     动效是否可用。关闭动画（FPS 上限为 0）或正在批量初始化控件时返回 false。
    /// </summary>
    public static bool IsEnabled =>
        Config.System.AnimationFpsLimit > 0 && !ModAnimation.AniExitsAnyControl();

    /// <summary>
    ///     动画速度倍率，用于把常量时长换算成实际时长。
    /// </summary>
    private static int Scaled(int duration) => IsEnabled ? Math.Max(duration, 1) : 1;

    // 缓动：进快出慢为主，强调时用轻微回弹
    public static ModAnimation.AniEase EaseOut => new ModAnimation.AniEaseOutFluent(ModAnimation.AniEasePower.Middle);
    public static ModAnimation.AniEase EaseIn => new ModAnimation.AniEaseInFluent(ModAnimation.AniEasePower.Middle);

    public static ModAnimation.AniEase EaseInOut =>
        new ModAnimation.AniEaseInoutFluent(ModAnimation.AniEasePower.Middle);

    public static ModAnimation.AniEase EaseSpring => new ModAnimation.AniEaseOutCar(0.35d);

    #endregion

    #region 播放

    /// <summary>
    ///     播放一组动画。name 为空则每次独立播放，同名会打断上一组。
    /// </summary>
    public static void Play(IList animations, string name = "")
    {
        if (animations is null || animations.Count == 0)
            return;
        ModAnimation.AniStart(animations, name);
    }

    /// <summary>
    ///     播放一组动画，并把元素作为动画组的宿主（便于随元素销毁而停止）。
    /// </summary>
    public static void Play(FrameworkElement host, IList animations, string name = "")
    {
        if (animations is null || animations.Count == 0)
            return;
        var group = string.IsNullOrEmpty(name) ? "motion-" + host.GetHashCode() : name;
        ModAnimation.AniStart(animations, group);
    }

    #endregion

    #region 基础组合

    /// <summary>淡入。</summary>
    public static List<ModAnimation.AniData> FadeIn(FrameworkElement element, int duration = Base, int delay = 0)
    {
        if (!IsEnabled)
        {
            element.Opacity = 1d;
            return [];
        }

        return [ModAnimation.AaOpacity(element, 1d - element.Opacity, Scaled(duration), delay, EaseOut)];
    }

    /// <summary>淡出。</summary>
    public static List<ModAnimation.AniData> FadeOut(FrameworkElement element, int duration = Fast, int delay = 0,
        double target = 0d)
    {
        if (!IsEnabled)
        {
            element.Opacity = target;
            return [];
        }

        return [ModAnimation.AaOpacity(element, target - element.Opacity, Scaled(duration), delay, EaseOut)];
    }

    /// <summary>从下方轻微上浮并淡入。</summary>
    public static List<ModAnimation.AniData> RiseIn(FrameworkElement element, double from = ShiftBase,
        int duration = Base, int delay = 0)
    {
        if (!IsEnabled)
        {
            element.Opacity = 1d;
            return [];
        }

        var translate = EnsureTranslate(element);
        translate.Y = from;
        return
        [
            ModAnimation.AaOpacity(element, 1d - element.Opacity, Scaled(duration), delay, EaseOut),
            ModAnimation.AaTranslateY(element, -from, Scaled(duration), delay, EaseOut)
        ];
    }

    /// <summary>从指定方向滑入并淡入。direction 为 -1 从右侧进入、1 从左侧进入。</summary>
    public static List<ModAnimation.AniData> SlideIn(FrameworkElement element, int direction = -1,
        double from = ShiftLarge, int duration = Base, int delay = 0)
    {
        if (!IsEnabled)
        {
            element.Opacity = 1d;
            return [];
        }

        var translate = EnsureTranslate(element);
        translate.X = from * direction;
        return
        [
            ModAnimation.AaOpacity(element, 1d - element.Opacity, Scaled(duration), delay, EaseOut),
            ModAnimation.AaTranslateX(element, -from * direction, Scaled(duration), delay, EaseOut)
        ];
    }

    /// <summary>缩放弹出并淡入，用于卡片、菜单、弹窗。</summary>
    public static List<ModAnimation.AniData> PopIn(FrameworkElement element, double from = ScaleIn,
        int duration = Base, int delay = 0)
    {
        if (!IsEnabled)
        {
            element.Opacity = 1d;
            return [];
        }

        element.RenderTransformOrigin = new Point(0.5d, 0.5d);
        var scale = EnsureScale(element);
        scale.ScaleX = from;
        scale.ScaleY = from;
        var delta = 1d - from;
        return
        [
            ModAnimation.AaOpacity(element, 1d - element.Opacity, Scaled(duration), delay, EaseSpring),
            ModAnimation.AaDouble(scale, ScaleTransform.ScaleXProperty, delta, Scaled(duration), delay, EaseSpring),
            ModAnimation.AaDouble(scale, ScaleTransform.ScaleYProperty, delta, Scaled(duration), delay, EaseSpring)
        ];
    }

    /// <summary>按下反馈：轻微缩小。</summary>
    public static void PressDown(FrameworkElement element, string group = "")
    {
        if (!IsEnabled)
            return;
        element.RenderTransformOrigin = new Point(0.5d, 0.5d);
        var scale = EnsureScale(element);
        var target = ScalePress;
        var delta = target - scale.ScaleX;
        if (Math.Abs(delta) < 0.001d)
            return;
        Play(element,
            new List<ModAnimation.AniData>
            {
                ModAnimation.AaDouble(scale, ScaleTransform.ScaleXProperty, delta, Fast, 0, EaseOut),
                ModAnimation.AaDouble(scale, ScaleTransform.ScaleYProperty, delta, Fast, 0, EaseOut)
            }, string.IsNullOrEmpty(group) ? "press-" + element.GetHashCode() : group);
    }

    /// <summary>松开反馈：带一点回弹地恢复。</summary>
    public static void PressUp(FrameworkElement element, double target = 1d, string group = "")
    {
        if (!IsEnabled)
            return;
        element.RenderTransformOrigin = new Point(0.5d, 0.5d);
        var scale = EnsureScale(element);
        var delta = target - scale.ScaleX;
        if (Math.Abs(delta) < 0.001d)
            return;
        Play(element,
            new List<ModAnimation.AniData>
            {
                ModAnimation.AaDouble(scale, ScaleTransform.ScaleXProperty, delta, Slow, 0, EaseSpring),
                ModAnimation.AaDouble(scale, ScaleTransform.ScaleYProperty, delta, Slow, 0, EaseSpring)
            }, string.IsNullOrEmpty(group) ? "press-" + element.GetHashCode() : group);
    }

    #endregion

    #region 视觉树工具

    private static TransformGroup GetTransformGroup(FrameworkElement element)
    {
        if (element.RenderTransform is TransformGroup group)
            return group;

        // 保留元素原有的变换，避免顶掉业务代码自己设置的 RenderTransform
        var created = new TransformGroup();
        if (element.RenderTransform is not null)
            created.Children.Add(element.RenderTransform);
        created.Children.Add(new TranslateTransform(0d, 0d));
        created.Children.Add(new ScaleTransform(1d, 1d));
        element.RenderTransform = created;
        return created;
    }

    private static TranslateTransform EnsureTranslate(FrameworkElement element)
    {
        var group = GetTransformGroup(element);
        foreach (var child in group.Children)
            if (child is TranslateTransform existing)
                return existing;
        var created = new TranslateTransform();
        group.Children.Insert(0, created);
        return created;
    }

    private static ScaleTransform EnsureScale(FrameworkElement element)
    {
        if (element.RenderTransform is ScaleTransform scale)
            return scale;

        var group = GetTransformGroup(element);
        foreach (var child in group.Children)
            if (child is ScaleTransform existing)
                return existing;

        var created = new ScaleTransform(1d, 1d);
        group.Children.Add(created);
        return created;
    }

    #endregion
}
