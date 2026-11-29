using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace PCL;

/// <summary>
///     右侧抽屉宿主。放在窗口最上层，调用 <see cref="Show" /> 时面板从右侧滑入，遮罩淡入，点击遮罩或按 Esc 关闭。
/// </summary>
public class MyDrawerHost : Grid
{
    private const double PanelWidth = 380d;

    private readonly Border _mask;
    private readonly Border _panel;
    private readonly TextBlock _titleBlock;
    private readonly ContentControl _contentHost;
    private readonly TranslateTransform _panelTranslate = new(PanelWidth, 0d);
    private bool _open;

    public MyDrawerHost()
    {
        Visibility = Visibility.Collapsed;
        Panel.SetZIndex(this, 50);

        _mask = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0x00, 0x00, 0x00, 0x00)),
            Opacity = 0d
        };
        _mask.MouseLeftButtonDown += (_, _) => Hide();
        Children.Add(_mask);

        _titleBlock = new TextBlock
        {
            FontSize = 15d,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(18d, 0d, 0d, 0d)
        };
        _titleBlock.SetResourceReference(TextBlock.ForegroundProperty, "ColorBrush1");

        var closeButton = new MyIconButton
        {
            SvgIcon = "lucide/x",
            Width = 28d,
            Height = 28d,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0d, 0d, 12d, 0d)
        };
        closeButton.Click += (_, _) => Hide();

        var header = new Grid { Height = 48d };
        header.Children.Add(_titleBlock);
        header.Children.Add(closeButton);

        var separator = new Border { Height = 1d, VerticalAlignment = VerticalAlignment.Bottom };
        separator.SetResourceReference(BackgroundProperty, "ColorBrushGray7");
        header.Children.Add(separator);

        _contentHost = new ContentControl
        {
            Margin = new Thickness(0d),
            Focusable = false
        };

        var body = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        body.Children.Add(header);
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _contentHost
        };
        body.Children.Add(new Border { Padding = new Thickness(18d, 14d, 18d, 18d), Child = scroll });

        _panel = new Border
        {
            Width = PanelWidth,
            HorizontalAlignment = HorizontalAlignment.Right,
            RenderTransform = _panelTranslate,
            CornerRadius = new CornerRadius(10d, 0d, 0d, 10d),
            Effect = new DropShadowEffect
            {
                BlurRadius = 24d,
                ShadowDepth = 0d,
                Opacity = 0.18d,
                Direction = 180d
            },
            Child = body
        };
        _panel.SetResourceReference(BackgroundProperty, "ColorBrushBackground");
        Children.Add(_panel);
    }

    public bool IsOpen => _open;

    /// <summary>打开抽屉并显示内容。</summary>
    public void Show(string title, UIElement content) => Show(title, content, null);

    /// <summary>
    ///     打开抽屉并显示内容。<paramref name="source" /> 非空时会从该元素的屏幕位置飞出一块形色相近的色块到抽屉，
    ///     形成共享元素转场的衔接。
    /// </summary>
    public void Show(string title, UIElement content, FrameworkElement? source)
    {
        _titleBlock.Text = title;
        _contentHost.Content = content;
        if (_open)
            return;
        _open = true;
        Visibility = Visibility.Visible;

        // 遮罩淡入
        _panelTranslate.X = PanelWidth;
        _panel.Opacity = 0.92d;
        ModAnimation.AniStart(new List<ModAnimation.AniData>
        {
            ModAnimation.AaOpacity(_mask, 0.30d - _mask.Opacity, ModMotion.Slow, 0, ModMotion.EaseOut),
            ModAnimation.AaTranslateX(_panel, -PanelWidth, ModMotion.Slow + 60, 0, ModMotion.EaseInOut),
            ModAnimation.AaOpacity(_panel, 0.08d, ModMotion.Base, 0, ModMotion.EaseOut)
        }, "drawer-show");

        if (source is not null)
            PlaySharedTransition(source);
    }

    /// <summary>共享元素转场：源元素位置 → 抽屉面板位置 的飞行色块。</summary>
    private void PlaySharedTransition(FrameworkElement source)
    {
        if (!ModMotion.IsEnabled || ActualWidth <= 0d || ActualHeight <= 0d)
            return;

        Rect from;
        try
        {
            from = source.TransformToAncestor(this).TransformBounds(new Rect(source.RenderSize));
        }
        catch (InvalidOperationException)
        {
            return;
        }

        if (from.Width < 1d || from.Height < 1d)
            return;

        Brush fill = new LinearGradientBrush(
            Color.FromRgb(0x13, 0x70, 0xF3),
            Color.FromRgb(0x48, 0x90, 0xF5),
            new Point(0d, 0d), new Point(1d, 1d));
        // 源元素自带背景时直接沿用，转场衔接更自然
        if (source is Border { Background: not null } sourceBorder)
            fill = sourceBorder.Background;

        var fly = new Border
        {
            Width = from.Width,
            Height = from.Height,
            CornerRadius = new CornerRadius(8d),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(from.X, from.Y, 0d, 0d),
            IsHitTestVisible = false,
            Background = fill,
            Opacity = 0.9d
        };
        Panel.SetZIndex(fly, 60);
        Children.Add(fly);

        // 目标：抽屉面板左侧一小段区域，视觉上"卡片被吸进抽屉"
        var targetWidth = Math.Min(PanelWidth * 0.55d, from.Width * 3d);
        var targetHeight = Math.Min(from.Height * 1.6d, from.Height * 3d);
        var targetX = ActualWidth - PanelWidth + 24d;
        var targetY = 70d;

        ModAnimation.AniStart(new List<ModAnimation.AniData>
        {
            ModAnimation.AaX(fly, targetX - from.X, ModMotion.Slow + 40, 0, ModMotion.EaseInOut),
            ModAnimation.AaY(fly, targetY - from.Y, ModMotion.Slow + 40, 0, ModMotion.EaseInOut),
            ModAnimation.AaWidth(fly, targetWidth - from.Width, ModMotion.Slow + 40, 0, ModMotion.EaseInOut),
            ModAnimation.AaHeight(fly, targetHeight - from.Height, ModMotion.Slow + 40, 0, ModMotion.EaseInOut),
            ModAnimation.AaOpacity(fly, -0.9d, ModMotion.Base, ModMotion.Slow / 2, ModMotion.EaseIn),
            ModAnimation.AaCode(() =>
            {
                if (fly.Parent is Panel parent)
                    parent.Children.Remove(fly);
            }, ModMotion.Slow + 100)
        }, "drawer-fly");
    }

    /// <summary>关闭抽屉。</summary>
    public void Hide()
    {
        if (!_open)
            return;
        _open = false;
        ModAnimation.AniStart(new List<ModAnimation.AniData>
        {
            ModAnimation.AaOpacity(_mask, -_mask.Opacity, ModMotion.Base, 0, ModMotion.EaseIn),
            ModAnimation.AaTranslateX(_panel, PanelWidth, ModMotion.Base + 40, 0, ModMotion.EaseIn),
            ModAnimation.AaCode(() =>
            {
                if (_open)
                    return;
                Visibility = Visibility.Collapsed;
                _contentHost.Content = null;
            }, ModMotion.Base + 80)
        }, "drawer-hide");
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Key == Key.Escape && _open)
        {
            Hide();
            e.Handled = true;
        }
    }
}
