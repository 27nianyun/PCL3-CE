using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace PCL;

/// <summary>
///     操作反馈：成功 / 失败 / 提醒的轻提示，以及作用在具体元素上的弹跳、抖动与错峰入场。
/// </summary>
public static class ModFeedback
{
    #region 轻提示

    public static void Success(string text) => HintService.Hint(text, HintType.Success);

    public static void Error(string text) => HintService.Hint(text, HintType.Error);

    public static void Warning(string text) => HintService.Hint(text, HintType.Warning);

    public static void Info(string text) => HintService.Hint(text, HintType.Info);

    #endregion

    #region 成功反馈

    /// <summary>
    ///     成功弹跳：元素先轻微放大，再回弹到原尺寸，用于确认类操作（保存、应用、复制完成）。
    /// </summary>
    public static void SuccessPop(FrameworkElement? element)
    {
        if (element is null || !ModMotion.IsEnabled)
            return;

        element.RenderTransformOrigin = new Point(0.5d, 0.5d);
        var scale = element.RenderTransform as ScaleTransform;
        if (scale is null)
        {
            scale = new ScaleTransform(1d, 1d);
            element.RenderTransform = scale;
        }

        ModAnimation.AniStart(new List<ModAnimation.AniData>
        {
            ModAnimation.AaDouble(scale, ScaleTransform.ScaleXProperty, 0.07d, ModMotion.Fast, 0, ModMotion.EaseOut),
            ModAnimation.AaDouble(scale, ScaleTransform.ScaleYProperty, 0.07d, ModMotion.Fast, 0, ModMotion.EaseOut),
            ModAnimation.AaDouble(scale, ScaleTransform.ScaleXProperty, -0.07d, ModMotion.Slow, 0, ModMotion.EaseSpring,
                true),
            ModAnimation.AaDouble(scale, ScaleTransform.ScaleYProperty, -0.07d, ModMotion.Slow, 0, ModMotion.EaseSpring,
                true)
        }, "success-pop-" + element.GetHashCode());
    }

    /// <summary>操作成功后短暂点亮一层柔和的高光。</summary>
    public static void SuccessGlow(FrameworkElement? element, Color? color = null)
    {
        if (element is null || !ModMotion.IsEnabled)
            return;
        var tint = color ?? Color.FromRgb(0x2E, 0xA0, 0x62);
        var original = element.Effect;
        var glow = new DropShadowEffect
        {
            Color = tint,
            BlurRadius = 18d,
            ShadowDepth = 0d,
            Opacity = 0d
        };
        element.Effect = glow;
        ModAnimation.AniStart(new List<ModAnimation.AniData>
        {
            ModAnimation.AaDouble(glow, DropShadowEffect.OpacityProperty, 0.55d, ModMotion.Base, 0,
                ModMotion.EaseOut),
            ModAnimation.AaDouble(glow, DropShadowEffect.OpacityProperty, -0.55d, ModMotion.Slow, 0,
                ModMotion.EaseOut, true),
            ModAnimation.AaCode(() =>
            {
                if (ReferenceEquals(element.Effect, glow))
                    element.Effect = original;
            }, ModMotion.Slow + 60, true)
        }, "success-glow-" + element.GetHashCode());
    }

    #endregion

    #region 错误反馈

    /// <summary>
    ///     错误抖动：左右快速抖动三次，用于校验失败、输入非法。
    /// </summary>
    public static void Shake(FrameworkElement? element)
    {
        if (element is null || !ModMotion.IsEnabled)
            return;

        var translate = element.RenderTransform as TranslateTransform;
        if (translate is null)
        {
            translate = new TranslateTransform(0d, 0d);
            element.RenderTransform = translate;
        }

        const int step = 46;
        var animations = new List<ModAnimation.AniData>();
        double[] offsets = [5d, -5d, 4d, -3d, 2d, 0d];
        for (var i = 0; i < offsets.Length; i++)
            animations.Add(ModAnimation.AaDouble(translate, TranslateTransform.XProperty,
                offsets[i] - (i == 0 ? 0d : offsets[i - 1]), step, i * step, ModMotion.EaseInOut));

        ModAnimation.AniStart(animations, "shake-" + element.GetHashCode());
    }

    #endregion

    #region 布局过渡

    /// <summary>
    ///     错峰入场：让一组元素依次淡入上浮，用于列表刷新、卡片铺开等布局变化。
    /// </summary>
    public static void Stagger(IEnumerable<FrameworkElement>? items, int interval = 34, double from = 10d,
        int delay = 0)
    {
        if (items is null || !ModMotion.IsEnabled)
            return;

        var index = 0;
        foreach (var item in items)
        {
            if (item is null || !item.IsVisible)
                continue;

            item.Opacity = 0d;
            var translate = item.RenderTransform as TranslateTransform;
            if (translate is null)
            {
                translate = new TranslateTransform(0d, 0d);
                item.RenderTransform = translate;
            }

            translate.Y = from;
            var start = delay + index * interval;
            ModAnimation.AniStart(new List<ModAnimation.AniData>
            {
                ModAnimation.AaOpacity(item, 1d, ModMotion.Base, start, ModMotion.EaseOut),
                ModAnimation.AaTranslateY(item, -from, ModMotion.Base, start, ModMotion.EaseOut)
            }, "stagger-" + item.GetHashCode());
            index++;
        }
    }

    #endregion
}
