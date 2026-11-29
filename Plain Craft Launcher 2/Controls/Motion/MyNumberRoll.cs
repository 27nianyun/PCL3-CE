using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace PCL;

/// <summary>
///     数字滚动文本。设置 <see cref="Value" /> 时会从旧值平滑滚动到新值，用于统计数字、进度、容量等场景。
/// </summary>
public class MyNumberRoll : TextBlock
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(MyNumberRoll),
        new PropertyMetadata(0d, OnValueChanged));

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public static readonly DependencyProperty FormatProperty = DependencyProperty.Register(
        nameof(Format), typeof(string), typeof(MyNumberRoll),
        new PropertyMetadata("0.##", OnFormatChanged));

    /// <summary>数值格式化字符串，默认保留最多两位小数。</summary>
    public string Format
    {
        get => (string)GetValue(FormatProperty);
        set => SetValue(FormatProperty, value);
    }

    public static readonly DependencyProperty PrefixProperty = DependencyProperty.Register(
        nameof(Prefix), typeof(string), typeof(MyNumberRoll), new PropertyMetadata("", OnFormatChanged));

    public string Prefix
    {
        get => (string)GetValue(PrefixProperty);
        set => SetValue(PrefixProperty, value);
    }

    public static readonly DependencyProperty SuffixProperty = DependencyProperty.Register(
        nameof(Suffix), typeof(string), typeof(MyNumberRoll), new PropertyMetadata("", OnFormatChanged));

    public string Suffix
    {
        get => (string)GetValue(SuffixProperty);
        set => SetValue(SuffixProperty, value);
    }

    public static readonly DependencyProperty RollDurationProperty = DependencyProperty.Register(
        nameof(RollDuration), typeof(int), typeof(MyNumberRoll), new PropertyMetadata(ModMotion.Emphasis));

    /// <summary>滚动时长（毫秒）。</summary>
    public int RollDuration
    {
        get => (int)GetValue(RollDurationProperty);
        set => SetValue(RollDurationProperty, value);
    }

    private double _display;
    private bool _inited;

    public MyNumberRoll()
    {
        Loaded += (_, _) =>
        {
            if (_inited)
                return;
            _display = Value;
            _inited = true;
            UpdateText();
        };
    }

    private static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not MyNumberRoll roll)
            return;

        var target = e.NewValue is double value ? value : 0d;
        if (!roll._inited)
        {
            roll._display = target;
            roll._inited = true;
            roll.UpdateText();
            return;
        }

        var delta = target - roll._display;
        if (!ModMotion.IsEnabled || Math.Abs(delta) < 0.0001d)
        {
            roll._display = target;
            roll.UpdateText();
            return;
        }

        var group = "number-roll-" + roll.GetHashCode();
        // 每帧回调传入的是增量，直接累加到当前显示值上
        ModAnimation.AniStart(
            ModAnimation.AaDouble(d =>
            {
                roll._display += Convert.ToDouble(d, CultureInfo.InvariantCulture);
                roll.UpdateText();
            }, delta, roll.RollDuration, 0, ModMotion.EaseOut),
            group);
    }

    private static void OnFormatChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MyNumberRoll roll && roll._inited)
            roll.UpdateText();
    }

    private void UpdateText()
    {
        var format = string.IsNullOrEmpty(Format) ? "0.##" : Format;
        Text = (Prefix ?? "") + _display.ToString(format, CultureInfo.CurrentCulture) + (Suffix ?? "");
    }
}
