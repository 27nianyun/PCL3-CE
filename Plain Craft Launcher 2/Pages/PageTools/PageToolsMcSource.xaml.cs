using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using PCL.Core.UI;

namespace PCL;

/// <summary>Minecraft 源码查阅页：在本机反编译指定版本，然后按类名搜索、阅读源码。</summary>
public partial class PageToolsMcSource
{
    private const int MaxRenderLines = 4000;

    private List<string> _index = [];
    private string _version = "";
    private string? _currentPath;
    private Process? _process;
    private readonly StringBuilder _log = new();

    private static readonly Regex TokenRegex = new(
        @"(?<comment>//.*$)|(?<string>""(?:\\.|[^""\\])*"")|(?<annotation>@\w+)|" +
        @"(?<keyword>\b(?:public|private|protected|static|final|class|interface|enum|extends|implements|void|int|long|float|double|boolean|byte|short|char|return|if|else|for|while|do|new|this|super|null|true|false|import|package|try|catch|finally|throw|throws|switch|case|default|break|continue|abstract|synchronized|volatile|transient|instanceof|native|assert|record|var|sealed|permits|yield)\b)|" +
        @"(?<number>\b\d[\d_]*(?:\.\d+)?[fFdDlL]?\b)",
        RegexOptions.Compiled);

    public PageToolsMcSource()
    {
        InitializeComponent();
        PageEnter += RefreshVersions;
        Loaded += (_, _) => RefreshVersions();
    }

    private void RefreshVersions()
    {
        var versions = new List<string>();
        foreach (var instance in SymbioTools.EnumerateAllInstances())
        {
            try
            {
                if (!instance.IsLoaded) instance.Load();
                var name = instance.Info?.VanillaName;
                if (!string.IsNullOrEmpty(name) && !versions.Contains(name)) versions.Add(name);
            }
            catch
            {
                // 读不到版本信息的实例跳过
            }
        }

        foreach (var ready in ModMcSource.ListReadyVersions())
            if (!versions.Contains(ready)) versions.Insert(0, ready);
        var current = (ComboVersion.Text ?? "").Trim();
        ComboVersion.Items.Clear();
        foreach (var version in versions)
            ComboVersion.Items.Add(new MyComboBoxItem { Content = version, Tag = version });
        if (!string.IsNullOrEmpty(current))
        {
            var matched = false;
            foreach (MyComboBoxItem item in ComboVersion.Items)
                if (item.Content?.ToString() == current)
                {
                    ComboVersion.SelectedItem = item;
                    matched = true;
                    break;
                }

            if (!matched) ComboVersion.Text = current;
        }

        if (ComboVersion.SelectedItem is null && string.IsNullOrEmpty(ComboVersion.Text) && ComboVersion.Items.Count > 0)
            ComboVersion.SelectedIndex = 0;
        if (_version.Length > 0) return;
        _version = SelectedVersion();
        if (_version.Length > 0) LoadIndex();
    }

    private void ComboVersion_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        var version = SelectedVersion();
        if (version.Length == 0 || version == _version) return;
        _version = version;
        LoadIndex();
    }

    private string SelectedVersion()
    {
        var text = (ComboVersion.Text ?? "").Trim();
        if (text.Length == 0)
            text = (ComboVersion.SelectedItem as MyComboBoxItem)?.Content?.ToString()?.Trim() ?? "";
        return text;
    }

    private void LoadIndex()
    {
        _index = ModMcSource.IsReady(_version) ? ModMcSource.Index(_version) : [];
        LabStatus.Text = _index.Count > 0
            ? $"{_version} 的源码已就绪，共 {_index.Count} 个类，输入类名即可搜索。"
            : $"{_version} 还没有生成源码，点「生成源码」开始（需要 Java 17 或更高版本）。";
        RenderList();
    }

    private void TextSearch_TextChanged(object sender, TextChangedEventArgs e) => RenderList();

    private void RenderList()
    {
        var query = TextSearch.Text;
        var paths = ModMcSource.Search(_index, query);
        PanClasses.Children.Clear();
        if (_index.Count == 0)
        {
            LabCount.Text = "";
            return;
        }

        LabCount.Text = paths.Count >= 300 ? "300+ 个结果" : $"{paths.Count} 个结果";
        foreach (var path in paths)
        {
            var name = path[(path.LastIndexOf('/') + 1)..];
            var package = path.Contains('/') ? path[..path.LastIndexOf('/')].Replace('/', '.') : "";
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 2, 4, 2) };
            panel.Children.Add(new TextBlock
            {
                Text = name, FontSize = 13, FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)Application.Current.FindResource("ColorBrush1")
            });
            panel.Children.Add(new TextBlock
            {
                Text = "  " + package, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 150,
                Foreground = (Brush)Application.Current.FindResource("ColorBrushGray3")
            });
            var border = new Border { Child = panel, Cursor = Cursors.Hand, Tag = path, CornerRadius = new CornerRadius(3) };
            var isCurrent = path == _currentPath;
            border.Background = isCurrent
                ? (Brush)Application.Current.FindResource("ColorBrushBg0")
                : Brushes.Transparent;
            border.MouseLeftButtonUp += (_, _) => OpenClass(path);
            PanClasses.Children.Add(border);
        }
    }

    private void OpenClass(string path)
    {
        var source = ModMcSource.ReadSource(_version, path);
        if (source is null)
        {
            HintService.Hint("读取源码文件失败。", HintType.Error);
            return;
        }

        _currentPath = path;
        LabClass.Text = ModMcSource.ToClassName(path) + "　（" + _version + "）";
        DocSource.Blocks.Clear();
        var lines = source.Replace("\r\n", "\n").Split('\n');
        var shown = Math.Min(lines.Length, MaxRenderLines);
        for (var i = 0; i < shown; i++)
        {
            var paragraph = new Paragraph { Margin = new Thickness(0) };
            paragraph.Inlines.Add(new Run((i + 1).ToString().PadLeft(5) + "  ")
            {
                Foreground = (Brush)Application.Current.FindResource("ColorBrushGray4")
            });
            AppendHighlighted(paragraph, lines[i]);
            DocSource.Blocks.Add(paragraph);
        }

        if (lines.Length > MaxRenderLines)
            DocSource.Blocks.Add(new Paragraph(new Run($"… 文件共 {lines.Length} 行，仅显示前 {MaxRenderLines} 行。")));
        ViewSource.ScrollToHome();
        RenderList();
    }

    /// <summary>轻量的 Java 高亮：注释、字符串、注解、关键字、数字各用主题里的一种蓝色或灰色。</summary>
    private static void AppendHighlighted(Paragraph paragraph, string line)
    {
        var plain = (Brush)Application.Current.FindResource("ColorBrush1");
        var keyword = (Brush)Application.Current.FindResource("ColorBrush2");
        var literal = (Brush)Application.Current.FindResource("ColorBrush4");
        var gray = (Brush)Application.Current.FindResource("ColorBrushGray3");
        var position = 0;
        foreach (Match match in TokenRegex.Matches(line))
        {
            if (match.Index > position)
                paragraph.Inlines.Add(new Run(line[position..match.Index]) { Foreground = plain });
            var run = new Run(match.Value);
            if (match.Groups["comment"].Success)
            {
                run.Foreground = gray;
                run.FontStyle = FontStyles.Italic;
            }
            else if (match.Groups["string"].Success || match.Groups["number"].Success)
                run.Foreground = literal;
            else
            {
                run.Foreground = keyword;
                if (match.Groups["keyword"].Success) run.FontWeight = FontWeights.SemiBold;
            }

            paragraph.Inlines.Add(run);
            position = match.Index + match.Length;
        }

        if (position < line.Length) paragraph.Inlines.Add(new Run(line[position..]) { Foreground = plain });
    }

    #region 生成

    private void BtnGenerate_Click(object sender, ModBase.RouteEventArgs e)
    {
        var version = SelectedVersion();
        if (!ModMcSource.IsVersionValid(version))
        {
            HintService.Hint("请选择或输入一个有效的游戏版本。", HintType.Error);
            return;
        }

        var java = ModMcSource.FindJava17();
        if (java is null)
        {
            ModMain.MyMsgBox("反编译工具需要 Java 17 或更高版本，但启动器没有找到。\n\n可以先在「设置 → 游戏 → Java」里让启动器下载或扫描 Java，再回来生成。",
                "缺少 Java", "确定");
            return;
        }

        if (ModMcSource.IsReady(version) &&
            ModMain.MyMsgBox($"{version} 的源码已经存在，重新生成会覆盖现有结果，通常需要几分钟。\n\n是否继续？",
                "重新生成源码", "重新生成", "取消") != 1) return;

        _version = version;
        _process?.Kill();
        _process?.Dispose();
        _process = null;
        _log.Clear();
        BtnGenerate.IsEnabled = false;
        BtnStop.IsEnabled = true;
        LabStatus.Text = $"正在准备 {version} 的源码生成…";
        PanLog.Visibility = Visibility.Visible;
        LogLine("使用 Java：" + java);
        ModBase.RunInNewThread(() =>
        {
            try
            {
                ModMcSource.EnsureToolAsync().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                FinishGenerate("准备失败：" + ex.Message, false);
                return;
            }

            var source = ModMcSource.SourceFolder(version);
            var process = ModMcSource.StartDecompile(java, version, Path.Combine(ModMcSource.Root, version + "-mapped.jar"), source);
            process.OutputDataReceived += (_, args) => { if (args.Data is not null) LogLine(args.Data); };
            process.ErrorDataReceived += (_, args) => { if (args.Data is not null) LogLine(args.Data); };
            process.Exited += (_, _) => FinishGenerate(
                ModMcSource.IsReady(version) ? "源码生成完成。" : "反编译进程已结束，但没有生成源码。",
                ModMcSource.IsReady(version));
            try
            {
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                _process = process;
                ModBase.RunInUi(() => LabStatus.Text = $"正在反编译 {version}，通常需要 3～10 分钟，可以切到其它页面，完成后会提示。");
            }
            catch (Exception ex)
            {
                FinishGenerate("启动反编译失败：" + ex.Message, false);
            }
        }, "McSource Generate");
    }

    private void LogLine(string line)
    {
        lock (_log)
        {
            if (_log.Length > 20000) _log.Remove(0, 10000);
            _log.AppendLine(line);
            var text = _log.ToString();
            ModBase.RunInUi(() => LabLog.Text = text[^Math.Min(text.Length, 4000)..]);
        }
    }

    private void FinishGenerate(string message, bool success)
    {
        ModBase.RunInUi(() =>
        {
            BtnGenerate.IsEnabled = true;
            BtnStop.IsEnabled = false;
            PanLog.Visibility = success ? Visibility.Collapsed : Visibility.Visible;
            LabStatus.Text = message + (success ? "" : " 可以展开下方日志查看原因。");
            if (success) LoadIndex();

            HintService.Hint(message, success ? HintType.Success : HintType.Error);
        });
    }

    private void BtnStop_Click(object sender, ModBase.RouteEventArgs e)
    {
        try
        {
            _process?.Kill();
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[McSource] 停止反编译失败", ModBase.LogLevel.Debug);
        }
    }

    private void BtnOpenFolder_Click(object sender, ModBase.RouteEventArgs e)
    {
        var version = SelectedVersion();
        if (!ModMcSource.IsReady(version))
        {
            HintService.Hint($"{version} 还没有生成源码。", HintType.Warning);
            return;
        }

        ModBase.OpenExplorer(ModMcSource.SourceFolder(version) + @"\");
    }

    /// <summary>不下载任何东西，直接在浏览器里查看（mcsrc.dev 在浏览器本地完成反编译）。</summary>
    private void BtnOnline_Click(object sender, ModBase.RouteEventArgs e)
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(ModMcSource.OnlineViewerFor(SelectedVersion()))
                { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[McSource] 打开在线查看站点失败", ModBase.LogLevel.Hint);
        }
    }

    #endregion
}
